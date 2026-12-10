using ForgeFleet.Contracts.Lifecycle;
namespace ForgeFleet.ControlPlane.GitHub;

/// <summary>
/// The narrow surface the stores depend on: mint a sealed installation token for a run's task, and revoke one
/// they already hold. It is an interface so a store test uses a substitute, and so a host with no App
/// credentials answers every call with the "nothing to do" case rather than a null a caller has to explain.
/// ADR-0039.
/// </summary>
public interface IGitHubCredentialClient
{
    /// <summary>Whether this host mints at all. A claim consults it to decide whether to ask.</summary>
    bool Enabled { get; }

    /// <summary>Mints for the repository URL the run snapshotted; null means the run is unbound.</summary>
    Task<GitHubCredentialOutcome> MintAsync(string? repositoryUrl, CancellationToken cancellationToken);

    Task<GitHubCredentialOutcome> RevokeAsync(
        GitHubInstallationCredential? sealedToken,
        CancellationToken cancellationToken);
}
