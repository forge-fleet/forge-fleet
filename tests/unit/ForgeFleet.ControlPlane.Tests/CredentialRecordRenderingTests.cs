using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.ControlPlane.Leases;

namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// Records that carry a plaintext credential must not render it. A generated <c>ToString()</c> includes every
/// positional property, so a single debug log line or a failed `Assert.Equal` would publish a live token —
/// which is the same reason <see cref="Integrations.InstallationToken"/> overrides it. ADR-0039.
/// </summary>
public sealed class CredentialRecordRenderingTests
{
    private const string AttemptToken = "attempt-token-plaintext";
    private const string InstallationToken = "ghs_installation_token_plaintext";
    private const string SteerKey = "steer-key-plaintext";

    [Fact]
    public void A_granted_lease_claim_does_not_render_either_token()
    {
        var granted = new LeaseClaim.Granted(
            new Lease
            {
                LeaseId = 1,
                RunId = 2,
                AttemptId = "attempt-1",
                WorkerId = "worker-1",
                LeaseEpoch = 3,
                ExpiresAt = DateTimeOffset.UnixEpoch,
                HeartbeatAt = DateTimeOffset.UnixEpoch,
            },
            TaskId: 1,
            CredentialToken: AttemptToken,
            InstallationToken: InstallationToken,
            SteerKey: SteerKey);

        var rendered = granted.ToString();

        Assert.DoesNotContain(AttemptToken, rendered, StringComparison.Ordinal);
        Assert.DoesNotContain(InstallationToken, rendered, StringComparison.Ordinal);
        Assert.DoesNotContain(SteerKey, rendered, StringComparison.Ordinal);
        Assert.Contains("attemptToken=present", rendered, StringComparison.Ordinal);
        Assert.Contains("installationToken=present", rendered, StringComparison.Ordinal);
        Assert.Contains("steerKey=present", rendered, StringComparison.Ordinal);
    }

    [Fact]
    public void A_granted_claim_with_no_credentials_says_none_rather_than_omitting_the_field()
    {
        var granted = new LeaseClaim.Granted(
            new Lease
            {
                LeaseId = 1,
                RunId = 2,
                AttemptId = "attempt-1",
                WorkerId = "worker-1",
                LeaseEpoch = 3,
                ExpiresAt = DateTimeOffset.UnixEpoch,
                HeartbeatAt = DateTimeOffset.UnixEpoch,
            });

        var rendered = granted.ToString();

        Assert.Contains("attemptToken=none", rendered, StringComparison.Ordinal);
        Assert.Contains("installationToken=none", rendered, StringComparison.Ordinal);
        Assert.Contains("steerKey=none", rendered, StringComparison.Ordinal);
    }

    [Fact]
    public void A_lease_response_does_not_render_either_token_or_the_steer_key()
    {
        var response = new LeaseResponse(
            LeaseId: 1,
            RunId: 2,
            TaskId: 3,
            RequirementsRevision: 7,
            RepositoryUrl: "https://github.com/acme/repo.git",
            Branch: "feature/issue-110",
            Instruction: "steer",
            AttemptId: "attempt-1",
            WorkerId: "worker-1",
            LeaseEpoch: 3,
            ExpiresAt: DateTimeOffset.UnixEpoch,
            HeartbeatAt: DateTimeOffset.UnixEpoch,
            AttemptToken: AttemptToken,
            CredentialExpiresAt: DateTimeOffset.UnixEpoch,
            CredentialRequestLimit: 10,
            CredentialMaxConcurrentRequests: 1,
            CredentialInputTokenLimit: 1000,
            CredentialOutputTokenLimit: 1000,
            InstallationToken: InstallationToken,
            InstallationTokenExpiresAt: DateTimeOffset.UnixEpoch,
            SteerKey: SteerKey);

        var rendered = response.ToString();

        Assert.DoesNotContain(AttemptToken, rendered, StringComparison.Ordinal);
        Assert.DoesNotContain(InstallationToken, rendered, StringComparison.Ordinal);
        Assert.DoesNotContain(SteerKey, rendered, StringComparison.Ordinal);
        Assert.Contains("attemptToken=present", rendered, StringComparison.Ordinal);
        Assert.Contains("installationToken=present", rendered, StringComparison.Ordinal);
        Assert.Contains("steerKey=present", rendered, StringComparison.Ordinal);
    }
}
