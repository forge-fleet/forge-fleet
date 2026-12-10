using ForgeFleet.ControlPlaneClients;

namespace ForgeFleet.Worker.Tests;

/// <summary>
/// The lease the Worker receives carries two plaintext credentials as positional properties, so a generated
/// <c>ToString()</c> would print them into a worker log line. ADR-0039.
/// </summary>
public sealed class WorkerLeaseRenderingTests
{
    [Fact]
    public void A_worker_lease_does_not_render_either_token()
    {
        var lease = new WorkerLease(
            1,
            2,
            3,
            DateTimeOffset.UnixEpoch,
            AttemptToken: "attempt-token-plaintext",
            AttemptId: "attempt-1",
            TaskId: 1,
            InstallationToken: "ghs_installation_token_plaintext",
            SteerKey: "steer-key-plaintext");

        var rendered = lease.ToString();

        Assert.DoesNotContain("attempt-token-plaintext", rendered, StringComparison.Ordinal);
        Assert.DoesNotContain("ghs_installation_token_plaintext", rendered, StringComparison.Ordinal);
        Assert.DoesNotContain("steer-key-plaintext", rendered, StringComparison.Ordinal);
        Assert.Contains("steerKey=present", rendered, StringComparison.Ordinal);
    }
}
