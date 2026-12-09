namespace ForgeFleet.Integrations.Tests;

/// <summary>
/// Stands in for GitHub's revoke endpoint. The mint tests never revoke, so it records the calls it did get
/// rather than asserting on them here; the Control Plane's tests own the revocation behaviour.
/// </summary>
public sealed class FakeTokenRevoker : IGitHubTokenRevoker
{
    public List<string> Revoked { get; } = [];

    public bool Unavailable { get; set; }

    public Task<InstallationTokenRevocation> RevokeAsync(string token, CancellationToken cancellationToken)
    {
        Revoked.Add(token);

        return Task.FromResult<InstallationTokenRevocation>(
            Unavailable
                ? new InstallationTokenRevocation.Unavailable("GitHub is unreachable.")
                : new InstallationTokenRevocation.Revoked());
    }
}
