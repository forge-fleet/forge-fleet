using System.Globalization;

namespace ForgeFleet.ControlPlane.Auth;

/// <summary>
/// The <c>token</c> command: mints a Development bearer token for an actor that is not a console user, which today is the
/// Worker. It is the host's own verb for the same reason <c>users</c> is — the signing key, the audience, and the capability
/// vocabulary are the host's, and a second minter written in a shell would drift from the bearer scheme that validates it.
/// ADR-0003, ADR-0025.
/// </summary>
/// <remarks>
/// The token is printed to stdout and nowhere else: it is a credential, so this command never writes it to a file (a caller
/// redirects it into the 0600 file a mount projects) and never logs it. A worker's token carries no capability: its
/// registration, lease, and command pull are authorized by the token's subject matching the worker id, not by a capability
/// (SPEC §9.1, ADR-0031, ADR-0025).
/// </remarks>
public static class TokenCommand
{
    public const string Verb = "token";

    private const string FlagActor = "--actor-id";
    private const string FlagCapability = "--capability";
    private const string FlagProjectId = "--project-id";

    private const string Usage =
        "usage: token --actor-id NAME [--project-id N] [--capability C]...\n"
        + "       Prints a Development bearer token to stdout. The token is a credential: redirect it into a 0600 file.";

    private static readonly string[] ValueOptions = [FlagActor, FlagCapability, FlagProjectId];

    /// <summary>
    /// Whether the process was started as the verb. A bare <c>token</c> counts: the command prints its usage rather than
    /// starting the API server, which is what the previous "at least two arguments" test did (ADR-0003).
    /// </summary>
    public static bool IsInvocation(string[] args) => CommandLine.IsVerb(args, Verb);

    public static int Run(string[] args, IAccessTokenIssuer issuer)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(issuer);

        // The verb may be preceded by `--`, so the arguments after the verb start at its index plus one.
        var verbAt = args.Length > 0 && args[0] == "--" ? 1 : 0;
        var options = CommandLine.Parse(args[(verbAt + 1)..], ValueOptions, [], out var parseError);
        if (options is null)
        {
            return Fail(parseError ?? "Invalid arguments.");
        }

        if (options.Value(FlagActor) is not { } actorId)
        {
            return Fail($"token needs --actor-id.\n{Usage}");
        }

        var projectId = options.Long(FlagProjectId, out var projectError);
        if (projectError is not null)
        {
            return Fail(projectError);
        }

        var declared = options.Values(FlagCapability);
        IReadOnlyList<string> capabilities = [];
        if (declared.Count > 0 && !CapabilityVocabulary.TryExpand(declared, out capabilities, out var capabilityError))
        {
            return Fail(capabilityError ?? "Invalid capability.");
        }

        var issued = issuer.Issue(new AccessTokenSubject
        {
            ActorId = actorId,
            ProjectId = projectId,
            Capabilities = capabilities,
        });

        // stdout carries the token and nothing else, so `> file` produces a file with nothing to strip; the file's mode is
        // the caller's to set. The expiry goes to stderr so a caller that captures stdout need not know which line is which.
        Console.WriteLine(issued.Token);
        Console.Error.WriteLine(
            $"token for '{actorId}' expires {issued.ExpiresAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}");
        return 0;
    }

    private static int Fail(string message)
    {
        Console.Error.WriteLine($"error: {message}");
        return 1;
    }
}
