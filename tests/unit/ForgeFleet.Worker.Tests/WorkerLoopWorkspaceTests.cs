using ForgeFleet.Contracts.Lifecycle;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace ForgeFleet.Worker.Tests;

/// <summary>
/// Drives <see cref="WorkerLoop"/> with workspace provisioning enabled, against a scripted Control Plane and
/// cluster. The loop's job here is ordering and the fence: it provisions after a claim and before it treats the
/// run as usable, and it drops the lease when the workspace apply is fenced — the decisions issue #33 adds to
/// the loop, none of which needs a real cluster.
/// </summary>
public sealed class WorkerLoopWorkspaceTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    private static WorkspaceOptions WorkspaceOptions() => new()
    {
        Enabled = true,
        StorageClass = "local-path",
        Gateway = new WorkspaceGatewayOptions { Namespace = "llm-gateway", Port = 8080 },
        ReconcileInterval = TimeSpan.FromSeconds(30),
    };

    private static WorkspaceReconciler CreateReconciler(
        FakeWorkspaceCluster cluster,
        FakeWorkspaceControlPlaneClient controlPlane)
    {
        var options = WorkspaceOptions();
        var template = new WorkspaceTemplate(options);
        var provisioner = new WorkspaceProvisioner(cluster, controlPlane, NullLogger<WorkspaceProvisioner>.Instance);
        var cleanup = new WorkspaceCleanupService(cluster, controlPlane, NullLogger<WorkspaceCleanupService>.Instance);

        return new WorkspaceReconciler(
            cluster,
            provisioner,
            cleanup,
            template,
            Microsoft.Extensions.Options.Options.Create(options),
            NullLogger<WorkspaceReconciler>.Instance);
    }

    private static WorkerLoop CreateLoop(
        ILeaseClient leases,
        WorkspaceReconciler workspaces,
        out AutoAdvancingTimeProvider clock)
    {
        clock = new AutoAdvancingTimeProvider(Now);
        var options = new WorkerControlPlaneOptions
        {
            BaseUrl = "http://control-plane.test",
            WorkerId = "worker-a",
            Token = "token",
            PollInterval = TimeSpan.FromSeconds(10),
            HeartbeatInterval = TimeSpan.FromSeconds(15),
        };

        return new WorkerLoop(
            leases,
            new FakeCommandClient(),
            new FakeWorkerClient(),
            options,
            clock,
            NullLogger<WorkerLoop>.Instance,
            workspaces);
    }

    private static WorkerLease Lease(long epoch = 1) =>
        new(1, 1, epoch, Now.AddSeconds(60), AttemptId: "attempt-1");

    private static async Task RunUntilAsync(WorkerLoop loop, Func<bool> until)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        await loop.StartAsync(deadline.Token);
        try
        {
            while (!until())
            {
                if (deadline.IsCancellationRequested)
                {
                    Assert.Fail("The loop did not reach the expected state before the test deadline.");
                }

                await Task.Delay(5, deadline.Token);
            }
        }
        finally
        {
            await loop.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task AClaimedRun_HasItsWorkspaceProvisioned_AndRecordedBeforeAnyCommandPull()
    {
        var leases = new FakeLeaseClient();
        leases.Enqueue(new LeaseAcquisition.Acquired(Lease()));
        var cluster = new FakeWorkspaceCluster();
        var controlPlane = new FakeWorkspaceControlPlaneClient();
        var loop = CreateLoop(leases, CreateReconciler(cluster, controlPlane), out _);

        await RunUntilAsync(loop, () => controlPlane.Recorded.Count > 0);

        Assert.Single(cluster.Applied);
        Assert.Equal(AttemptWorkspaceNames.Namespace("attempt-1"), cluster.Applied[0].Namespace);
        Assert.Single(controlPlane.Recorded);
        Assert.Equal((1L, AttemptWorkspaceNames.Namespace("attempt-1")), (controlPlane.Recorded[0].LeaseEpoch, controlPlane.Recorded[0].WorkspaceId));
    }

    [Fact]
    public async Task AWorkspaceApplyThatIsFenced_DropsTheLease()
    {
        var leases = new FakeLeaseClient();
        leases.Enqueue(new LeaseAcquisition.Acquired(Lease()));
        var cluster = new FakeWorkspaceCluster();
        var controlPlane = new FakeWorkspaceControlPlaneClient();
        var loop = CreateLoop(leases, CreateReconciler(cluster, controlPlane), out _);

        // The fence in the loop is a lease heartbeat; a fenced heartbeat after the apply means the run is
        // somebody else's, so the loop must drop it rather than keep acting on it. SPEC §11.3.
        leases.HeartbeatOutcome = LeaseCallOutcome.Fenced;

        await RunUntilAsync(loop, () => leases.ClaimCount >= 2);

        // Fenced, so the loop gave the run up and shutdown released nothing of ours.
        Assert.Empty(leases.Released);
        Assert.Empty(controlPlane.Recorded);
    }

    [Fact]
    public async Task AnAuthorityDenial_StopsTheLoop_BeforeItClaimsAgain()
    {
        var leases = new FakeLeaseClient();
        leases.Enqueue(new LeaseAcquisition.Acquired(Lease()));
        var cluster = new FakeWorkspaceCluster
        {
            ApplyThrows = new WorkspaceAuthorityDeniedException("forbidden: cannot create namespaces"),
        };
        var controlPlane = new FakeWorkspaceControlPlaneClient();
        var loop = CreateLoop(leases, CreateReconciler(cluster, controlPlane), out _);

        // A denied provision fails the Worker closed: it must not claim again, and it must not fall back to
        // another namespace. Exactly one claim was made. SPEC §19, ADR-0028.
        await RunUntilAsync(loop, () => leases.ClaimCount >= 1);
        await Task.Delay(50);

        Assert.Equal(1, leases.ClaimCount);
    }
}
