namespace ForgeFleet.Integrations;

/// <summary>
/// The one mint-and-revoke surface a host calls, so the Control Plane does not spawn the CLI and the CLI is
/// not a second implementation. Both resolve an <see cref="IGitHubTokenBroker"/> from the container, which
/// is what lets a test assert they reach the same code. SPEC §18.1, ADR-0039.
/// </summary>
public interface IGitHubTokenBroker
{
    /// <summary>
    /// Mints the token a claimed run carries: one repository, and exactly the permissions an attempt needs.
    /// Every failure is a <see cref="GitHubIntegrationException"/>; nothing degrades to a broader credential.
    /// </summary>
    Task<InstallationToken> MintAttemptTokenAsync(
        GitHubRepositoryReference repository,
        CancellationToken cancellationToken);

    /// <summary>
    /// Mints a token for an explicit repository set and permission set, which is what the one-shot
    /// <c>issue</c> command asks for. It exists so the CLI and the Control Plane share this one
    /// implementation instead of each composing a mint; the client still refuses any permission outside the
    /// allowlist. SPEC §18.1.
    /// </summary>
    Task<InstallationToken> MintAsync(
        IReadOnlyCollection<string> repositories,
        IReadOnlyCollection<GitHubPermission>? permissions,
        CancellationToken cancellationToken);

    /// <summary>Withdraws a token that is no longer needed, before its own expiry.</summary>
    Task<InstallationTokenRevocation> RevokeAsync(string token, CancellationToken cancellationToken);
}
