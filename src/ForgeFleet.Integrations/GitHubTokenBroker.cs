namespace ForgeFleet.Integrations;

/// <summary>
/// The broker both callers share: it composes the mint sequence and the revoke call rather than each caller
/// composing them differently. SPEC §18.1, ADR-0039.
/// </summary>
/// <remarks>
/// The attempt's permissions are fixed here rather than passed in, because "least permissions the run needs"
/// is the contract the issue names and a caller-supplied set is what a caller can widen. A run clones,
/// branches, pushes, opens a PR, and reads its own checks; nothing else.
/// </remarks>
public sealed class GitHubTokenBroker(
    GitHubAppTokenService tokenService,
    IGitHubTokenRevoker revoker) : IGitHubTokenBroker
{
    /// <summary>
    /// The permissions a run's installation token carries, and no others: write the branch and the PR, read
    /// the checks it must wait on. Metadata read is implicit in every installation token, so it is listed
    /// rather than relied upon. SPEC §17 SEC-05, §18.1.
    /// </summary>
    public static IReadOnlyList<GitHubPermission> AttemptPermissions { get; } =
    [
        new() { Name = GitHubPermissionName.Metadata, Level = GitHubPermissionLevel.Read },
        new() { Name = GitHubPermissionName.Contents, Level = GitHubPermissionLevel.Write },
        new() { Name = GitHubPermissionName.PullRequests, Level = GitHubPermissionLevel.Write },
        new() { Name = GitHubPermissionName.Checks, Level = GitHubPermissionLevel.Read },
    ];

    public Task<InstallationToken> MintAttemptTokenAsync(
        GitHubRepositoryReference repository,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(repository);

        return tokenService.IssueAsync([repository.Name], AttemptPermissions, cancellationToken);
    }

    public Task<InstallationToken> MintAsync(
        IReadOnlyCollection<string> repositories,
        IReadOnlyCollection<GitHubPermission>? permissions,
        CancellationToken cancellationToken) =>
        tokenService.IssueAsync(repositories, permissions, cancellationToken);

    public Task<InstallationTokenRevocation> RevokeAsync(string token, CancellationToken cancellationToken) =>
        revoker.RevokeAsync(token, cancellationToken);
}
