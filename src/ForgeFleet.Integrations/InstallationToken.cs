namespace ForgeFleet.Integrations;

/// <summary>
/// A short-lived installation token and its scope. A token is a bearer credential; this record
/// deliberately exposes only what a caller needs to use it and nothing that would let it be
/// confused with the App key. SPEC §18.1.
/// </summary>
public sealed record InstallationToken
{
    public required string Token { get; init; }

    /// <summary>When GitHub will stop accepting the token. GitHub caps installation tokens at one hour.</summary>
    public required DateTimeOffset ExpiresAt { get; init; }

    /// <summary>Repository names the token is limited to. Empty would mean all installed repositories.</summary>
    public required IReadOnlyCollection<string> RepositoryNames { get; init; }

    public required IReadOnlyCollection<GitHubPermission> Permissions { get; init; }

    public override string ToString() =>
        $"InstallationToken(expires={ExpiresAt:O}, repos={RepositoryNames.Count}, permissions={Permissions.Count})";
}
