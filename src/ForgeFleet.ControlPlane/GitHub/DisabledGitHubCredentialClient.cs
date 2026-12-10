using ForgeFleet.Contracts.Lifecycle;
namespace ForgeFleet.ControlPlane.GitHub;

/// <summary>
/// The fail-closed client a host without App credentials resolves: a claim needs no installation token, and a
/// revoke has nothing to withdraw. It is the GitHub analogue of <c>DisabledLifecycleGatewayClient</c>, so a
/// store built without the feature behaves as it did before it existed rather than throwing.
/// ADR-0039.
/// </summary>
public sealed class DisabledGitHubCredentialClient : IGitHubCredentialClient
{
    public static DisabledGitHubCredentialClient Instance { get; } = new();

    public bool Enabled => false;

    public Task<GitHubCredentialOutcome> MintAsync(string? repositoryUrl, CancellationToken cancellationToken) =>
        Task.FromResult<GitHubCredentialOutcome>(new GitHubCredentialOutcome.NotRequired());

    public Task<GitHubCredentialOutcome> RevokeAsync(
        GitHubInstallationCredential? sealedToken,
        CancellationToken cancellationToken) =>
        Task.FromResult<GitHubCredentialOutcome>(new GitHubCredentialOutcome.NothingToRevoke());
}
