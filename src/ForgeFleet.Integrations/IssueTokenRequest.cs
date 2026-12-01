namespace ForgeFleet.Integrations;

/// <summary>
/// A validated request to mint one installation token. Parsing has already happened, so this
/// carries values the service can use without re-checking their shape.
/// </summary>
public sealed record IssueTokenRequest
{
    /// <summary>
    /// Repository names, without their owner. A token is scoped to repositories the configured
    /// installation already covers, so the owner selects nothing. SPEC §18.1.
    /// </summary>
    public required IReadOnlyList<string> Repositories { get; init; }

    /// <summary>Null means "the attempt defaults", not "no permissions".</summary>
    public IReadOnlyCollection<GitHubPermission>? Permissions { get; init; }
}
