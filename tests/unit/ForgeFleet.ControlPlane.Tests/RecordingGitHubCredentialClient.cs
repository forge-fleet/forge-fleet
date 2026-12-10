using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.ControlPlane.GitHub;

namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// Stands in for the Control Plane's GitHub token surface: it mints a recognisable token, records every revoke it
/// was asked for, and never reaches GitHub. The token string is distinctive so a test can search every persisted
/// table and every log line for it. ADR-0039.
/// </summary>
public sealed class RecordingGitHubCredentialClient : IGitHubCredentialClient
{
    /// <summary>The token every mint returns. Unique enough that a leaked substring is unmistakable.</summary>
    public const string TokenValue = "ghs_test_installation_token_do_not_persist";

    public List<GitHubInstallationCredential> Revoked { get; } = [];

    public int MintCount { get; private set; }

    /// <summary>When set, a mint answers with a failure instead of a token.</summary>
    public bool MintFails { get; set; }

    /// <summary>When set, a revoke answers with the disabled client's "nothing to withdraw" rather than success.</summary>
    public bool RevokeFindsNothing { get; set; }

    public bool RevokeFails { get; set; }

    public bool Enabled { get; set; } = true;

    public DateTimeOffset ExpiresAt { get; set; } = DateTimeOffset.UtcNow.AddMinutes(60);

    /// <summary>When set, every mint reports that the run needs no token rather than returning one.</summary>
    public bool NotRequired { get; set; }

    public Task<GitHubCredentialOutcome> MintAsync(string? repositoryUrl, CancellationToken cancellationToken)
    {
        MintCount++;

        if (NotRequired)
        {
            return Task.FromResult<GitHubCredentialOutcome>(new GitHubCredentialOutcome.NotRequired());
        }

        return Task.FromResult<GitHubCredentialOutcome>(
            MintFails
                ? new GitHubCredentialOutcome.Failed("GitHub is unreachable.")
                : new GitHubCredentialOutcome.Minted(TokenValue, new GitHubInstallationCredential($"sealed::{repositoryUrl}", ExpiresAt)));
    }

    public Task<GitHubCredentialOutcome> RevokeAsync(
        GitHubInstallationCredential? sealedToken,
        CancellationToken cancellationToken)
    {
        if (sealedToken is null)
        {
            return Task.FromResult<GitHubCredentialOutcome>(new GitHubCredentialOutcome.NothingToRevoke());
        }

        Revoked.Add(sealedToken);

        if (RevokeFails)
        {
            return Task.FromResult<GitHubCredentialOutcome>(new GitHubCredentialOutcome.RevokeFailed("GitHub is unreachable."));
        }

        return Task.FromResult<GitHubCredentialOutcome>(
            RevokeFindsNothing
                ? new GitHubCredentialOutcome.NothingToRevoke()
                : new GitHubCredentialOutcome.Revoked(GitHubStillAcceptedIt: true));
    }
}
