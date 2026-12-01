namespace ForgeFleet.Integrations;

/// <summary>
/// Requests an installation token from GitHub for exactly the repositories and permissions
/// asked for. It is separated from the HTTP client so the request body — the part that carries
/// the security decision — is testable without a network. SPEC §17 SEC-05, §18.1.
/// </summary>
public interface IGitHubInstallationTokenClient
{
    Task<InstallationToken> CreateInstallationTokenAsync(
        string appJwt,
        IReadOnlyCollection<string> repositoryNames,
        IReadOnlyCollection<GitHubPermission> permissions,
        CancellationToken cancellationToken);
}
