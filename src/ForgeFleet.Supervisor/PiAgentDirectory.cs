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
    public static string Create()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"forge-fleet-pi-{Guid.NewGuid():N}");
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
        var path = Path.Combine(agentDirectory, "models.json");
        var bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(json);

        if (OperatingSystem.IsWindows())
        {
            await File.WriteAllBytesAsync(path, bytes, cancellationToken).ConfigureAwait(false);
            return;
        }

        // Create the token-bearing file at 0600 rather than writing it and narrowing the mode afterwards: the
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
