using System.Text;
using System.Text.Json;

namespace ForgeFleet.Supervisor;

/// <summary>
/// Owns the per-session credential directory: creates it at the final restrictive mode, writes the attempt token only
/// into a <c>0600</c> <c>models.json</c>, and removes the directory on every terminal path. The provider key never
/// enters this type. SPEC §16.7, LLM-01.
/// </summary>
internal sealed class PiAgentDirectory(ILogger logger)
{
    /// <summary>
    /// Creates the session's directory. In the child-process transport it lives under the temp directory, which Pi shares
    /// because it is a child of this process. In the bridge transport it must live on the volume both containers mount,
    /// because Pi reads it from the other container; <paramref name="root"/> is that mount as this host sees it.
    /// LLM-01, ADR-0045.
    /// </summary>
    public static string Create(string? root = null)
    {
        var directory = Path.Combine(root ?? Path.GetTempPath(), $"forge-fleet-pi-{Guid.NewGuid():N}");
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(directory);
        }
        else
        {
            // Create with the final mode instead of narrowing after the fact: the token-bearing directory must never
            // exist with permissions another user can use. UnixCreateMode is masked by umask, which can only remove
            // bits, so a 0700 request cannot become more permissive. LLM-01.
            Directory.CreateDirectory(
                directory,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        return directory;
    }

    public static async Task WriteModelsJsonAsync(
        string agentDirectory,
        string attemptToken,
        PiSessionConfiguration configuration,
        CancellationToken cancellationToken)
    {
        var document = new Dictionary<string, object?>
        {
            ["providers"] = new Dictionary<string, object?>
            {
                [configuration.ProviderId] = new Dictionary<string, object?>
                {
                    ["baseUrl"] = configuration.GatewayBaseUrl,
                    ["api"] = "openai-completions",
                    ["apiKey"] = attemptToken,
                    ["models"] = new[] { new Dictionary<string, object?> { ["id"] = configuration.Model } },
                },
            },
        };

        var json = JsonSerializer.Serialize(document, PiRpcJson.SerializerOptions);
        await WriteSecretFileAsync(
            Path.Combine(agentDirectory, "models.json"),
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(json),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Writes the extension channel's attempt key beside <c>models.json</c>. It is a separate <c>0600</c> file so the
    /// key never appears in Pi's model configuration or in an environment value inherited by a tool. The extension
    /// reads it once and unlinks it; the adapter removes it after the health check on every path. SPEC §16.3.
    /// </summary>
    public static Task WriteSteerKeyAsync(string agentDirectory, string steerKey, CancellationToken cancellationToken) =>
        WriteSecretFileAsync(
            Path.Combine(agentDirectory, "steer-key"),
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(steerKey),
            cancellationToken);

    /// <summary>
    /// Removes the extension key after the one health check that needs it. The extension normally unlinks its copy
    /// first; this covers the case where it failed to load, so a queue-only session does not leave the key on disk
    /// for the life of the run. A failure here is still covered by the directory cleanup on stop. SPEC §16.3.
    /// </summary>
    public static void DeleteSteerKeyFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The 0600 file remains inside the 0700 directory until the session cleanup removes both.
        }
    }

    private static async Task WriteSecretFileAsync(string path, byte[] bytes, CancellationToken cancellationToken)
    {
        if (OperatingSystem.IsWindows())
        {
            await File.WriteAllBytesAsync(path, bytes, cancellationToken).ConfigureAwait(false);
            return;
        }

        // Create the credential-bearing file at 0600 rather than writing it and narrowing the mode afterwards: the
        // credential must never exist in a file another user can read. LLM-01.
        var streamOptions = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
        };
        await using var stream = new FileStream(path, streamOptions);
        await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
    }

    public void Delete(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch (DirectoryNotFoundException)
        {
            // The reap cleanup and an explicit stop can delete the same directory; the loser sees it already gone.
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The path is removed on a best-effort basis; the failure does not turn a stopped session into a start.
            // The path itself is not logged: it names a directory that held the attempt token. LLM-01.
            logger.LogWarning(
                exception,
                "The token-bearing Pi agent directory could not be deleted; the session is still stopped.");
        }
    }
}
