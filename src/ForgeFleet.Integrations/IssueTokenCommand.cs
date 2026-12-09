namespace ForgeFleet.Integrations;

/// <summary>
/// The <c>issue</c> command: turn arguments into an <see cref="IssueTokenRequest"/>, mint a token,
/// and report its shape. Kept out of <c>Program.cs</c> so it can be resolved as a service and
/// tested without a process.
/// </summary>
public sealed class IssueTokenCommand(
    IGitHubTokenBroker broker,
    CommandOutput output)
{
    /// <summary>Exit codes, so a caller and a test agree on what happened.</summary>
    public const int Success = 0;
    public const int InvalidArguments = 2;
    public const int KeyRejected = 3;
    public const int IntegrationFailed = 4;

    /// <summary>
    /// Parses, issues, and reports. The token itself is never written: only its expiry and the
    /// scope that was requested, which is what a caller can safely keep in a log.
    /// </summary>
    public async Task<int> RunAsync(
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(arguments);

        IssueTokenRequest request;
        try
        {
            request = Parse(arguments);
        }
        catch (ArgumentException ex)
        {
            await output.Error
                .WriteLineAsync($"invalid: {ex.Message}".AsMemory(), cancellationToken)
                .ConfigureAwait(false);
            return InvalidArguments;
        }

        try
        {
            // The CLI is not a second implementation: it asks the broker the Control Plane also uses, so a
            // change to the mint sequence reaches both or neither. SPEC §18.1, ADR-0039.
            var token = await broker
                .MintAsync(request.Repositories, request.Permissions, cancellationToken)
                .ConfigureAwait(false);

            await output.Out
                .WriteLineAsync(
                    $"issued: expires={token.ExpiresAt:O} repositories={token.RepositoryNames.Count} permissions={token.Permissions.Count}".AsMemory(),
                    cancellationToken)
                .ConfigureAwait(false);
            await output.Out
                .WriteLineAsync(
                    $"permissions: {string.Join(", ", token.Permissions.Select(p => $"{p.Name}:{p.Level}"))}".AsMemory(),
                    cancellationToken)
                .ConfigureAwait(false);

            return Success;
        }
        catch (PrivateKeyRejectedException ex)
        {
            await output.Error
                .WriteLineAsync($"refused: {ex.Message}".AsMemory(), cancellationToken)
                .ConfigureAwait(false);
            return KeyRejected;
        }
        catch (GitHubIntegrationException ex)
        {
            await output.Error
                .WriteLineAsync($"failed: {ex.Message}".AsMemory(), cancellationToken)
                .ConfigureAwait(false);
            return IntegrationFailed;
        }
    }

    /// <summary>
    /// Reads <c>--repo owner/name</c> and <c>--permission name:level</c>. A malformed value is an
    /// <see cref="ArgumentException"/> rather than an integration error, because nothing has been
    /// sent to GitHub yet and the fix is to correct the command line.
    /// </summary>
    public static IssueTokenRequest Parse(IReadOnlyList<string> arguments)
    {
        var repositories = ReadValues(arguments, "--repo").Select(RepositoryName).ToArray();
        var permissions = ReadValues(arguments, "--permission").Select(ParsePermission).ToArray();

        if (repositories.Length == 0)
        {
            // Caught here rather than downstream: with nothing named, the token request would be
            // refused for a reason that reads like a credentials failure instead of a typo.
            throw new ArgumentException("At least one --repo owner/name is required.");
        }

        return new IssueTokenRequest
        {
            Repositories = repositories,
            Permissions = permissions.Length == 0 ? null : permissions,
        };
    }

    private static List<string> ReadValues(IReadOnlyList<string> arguments, string name)
    {
        var values = new List<string>();
        for (var i = 0; i < arguments.Count - 1; i++)
        {
            if (string.Equals(arguments[i], name, StringComparison.Ordinal))
            {
                values.Add(arguments[i + 1]);
            }
        }

        return values;
    }

    private static string RepositoryName(string value)
    {
        var parts = value.Split(
            '/',
            2,
            StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

        if (parts.Length != 2)
        {
            throw new ArgumentException($"'{value}' is not an owner/name repository reference.");
        }

        return parts[1];
    }

    private static GitHubPermission ParsePermission(string value)
    {
        var parts = value.Split(':', 2, StringSplitOptions.TrimEntries);
        if (parts.Length != 2)
        {
            throw new ArgumentException($"'{value}' is not a name:level permission.");
        }

        return new GitHubPermission { Name = parts[0], Level = parts[1] };
    }
}
