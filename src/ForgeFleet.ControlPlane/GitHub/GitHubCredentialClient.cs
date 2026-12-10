using ForgeFleet.Contracts.Lifecycle;
namespace ForgeFleet.ControlPlane.GitHub;

/// <summary>
/// The production <see cref="IGitHubCredentialClient"/>: a thin pass-through to
/// <see cref="GitHubCredentialService"/>, which owns the sealing and the broker. It exists so the stores depend
/// on one narrow interface rather than on the service's persistence helpers as well.
/// </summary>
internal sealed class GitHubCredentialClient(GitHubCredentialService service) : IGitHubCredentialClient
{
    public bool Enabled => service.Enabled;

    public Task<GitHubCredentialOutcome> MintAsync(string? repositoryUrl, CancellationToken cancellationToken) =>
        service.MintAsync(repositoryUrl, cancellationToken);

    public Task<GitHubCredentialOutcome> RevokeAsync(
        GitHubInstallationCredential? sealedToken,
        CancellationToken cancellationToken) =>
        service.RevokeAsync(sealedToken, cancellationToken);
}
