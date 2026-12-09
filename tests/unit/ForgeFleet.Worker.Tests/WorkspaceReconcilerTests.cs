using ForgeFleet.Contracts.Lifecycle;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace ForgeFleet.Worker.Tests;

/// <summary>
/// The reconcile decisions: a claim provisions once and converges on a second pass, a lost lease stops before
/// the record, an RBAC denial fails closed, and cleanup moves <c>InProgress → Succeeded</c> with a retry path
/// that leaves the outcome alone. None of it needs a cluster (issue #33).
/// </summary>
public sealed class WorkspaceReconcilerTests
{
    private static WorkspaceOptions Options() => new()
    {
        Enabled = true,
        StorageClass = "local-path",
        Gateway = new WorkspaceGatewayOptions { Namespace = "llm-gateway", Port = 8080 },
    };

    private static WorkspaceReconciler CreateReconciler(
        FakeWorkspaceCluster cluster,
        FakeWorkspaceControlPlaneClient controlPlane)
    {
        var options = Options();
        var template = new WorkspaceTemplate(options);
        var provisioner = new WorkspaceProvisioner(
            cluster,
            controlPlane,
            NullLogger<WorkspaceProvisioner>.Instance);
        var cleanup = new WorkspaceCleanupService(
            cluster,
            controlPlane,
            NullLogger<WorkspaceCleanupService>.Instance);

        return new WorkspaceReconciler(
            cluster,
            provisioner,
            cleanup,
            template,
            Microsoft.Extensions.Options.Options.Create(options),
            NullLogger<WorkspaceReconciler>.Instance);
    }

    private static WorkspaceFence Held() => _ => Task.FromResult(true);

    private static WorkerLease Lease(long epoch = 1) =>
        new(1, 1, epoch, DateTimeOffset.UtcNow.AddSeconds(60), AttemptId: "attempt-1");

    [Fact]
    public async Task AClaimedRun_ProvisionsOnce_AndASecondPassConvergesWithoutReapplying()
    {
        var cluster = new FakeWorkspaceCluster();
        var controlPlane = new FakeWorkspaceControlPlaneClient();
        var reconciler = CreateReconciler(cluster, controlPlane);
        var lease = Lease();

        var first = await reconciler.EnsureAsync(lease, Held(), CancellationToken.None);
        var second = await reconciler.EnsureAsync(lease, Held(), CancellationToken.None);

        Assert.IsType<WorkspaceProvisionOutcome.Provisioned>(first);
        Assert.IsType<WorkspaceProvisionOutcome.Provisioned>(second);

        // Exactly one namespace apply, one record: a second pass at the same epoch converges rather than creating
        // a second namespace. SPEC §16.8.
        Assert.Single(cluster.Applied);
        Assert.Single(controlPlane.Recorded);
    }

    [Fact]
    public async Task AReClaimAtAHigherEpoch_ReappliesTheSameDeterministicNamespace()
    {
        var cluster = new FakeWorkspaceCluster();
        var controlPlane = new FakeWorkspaceControlPlaneClient();
        var reconciler = CreateReconciler(cluster, controlPlane);

        await reconciler.EnsureAsync(Lease(epoch: 1), Held(), CancellationToken.None);
        await reconciler.EnsureAsync(Lease(epoch: 2), Held(), CancellationToken.None);

        // A restart at a higher epoch re-applies — an in-memory marker cannot be trusted across a restart — but
        // it is the same namespace, so nothing is duplicated. SPEC §11.3, §16.8.
        Assert.Equal(2, cluster.Applied.Count);
        Assert.All(cluster.Applied, state => Assert.Equal(AttemptWorkspaceNames.Namespace("attempt-1"), state.Namespace));
        Assert.Equal([1L, 2L], controlPlane.Recorded.Select(r => r.LeaseEpoch));
    }

    [Fact]
    public async Task ALeaseLostBetweenApplyAndRecord_StopsBeforeRecordingAnything()
    {
        var cluster = new FakeWorkspaceCluster();
        var controlPlane = new FakeWorkspaceControlPlaneClient();
        var reconciler = CreateReconciler(cluster, controlPlane);

        // The fence says "held" before the apply and "lost" after it, which is the window a superseded worker
        // must not record through. The namespace exists, but it is the new holder's to reconcile. SPEC §11.3.
        var calls = 0;
        WorkspaceFence fence = _ => Task.FromResult(Interlocked.Increment(ref calls) == 1);

        var outcome = await reconciler.EnsureAsync(Lease(), fence, CancellationToken.None);

        Assert.IsType<WorkspaceProvisionOutcome.Fenced>(outcome);
        Assert.Empty(controlPlane.Recorded);
    }

    [Fact]
    public async Task AFencedClaim_CreatesNothing_ForTheNewHoldersEpoch()
    {
        var cluster = new FakeWorkspaceCluster();
        var controlPlane = new FakeWorkspaceControlPlaneClient();
        var reconciler = CreateReconciler(cluster, controlPlane);

        var outcome = await reconciler.EnsureAsync(Lease(), _ => Task.FromResult(false), CancellationToken.None);

        Assert.IsType<WorkspaceProvisionOutcome.Fenced>(outcome);
        Assert.Empty(cluster.Applied);
        Assert.Empty(controlPlane.Recorded);
    }

    [Fact]
    public async Task AnUnrecordedWorkspace_KeepsTheLeaseSoTheNextPassRecordsIt()
    {
        var cluster = new FakeWorkspaceCluster();
        var controlPlane = new FakeWorkspaceControlPlaneClient { RecordSucceeds = false };
        var reconciler = CreateReconciler(cluster, controlPlane);

        var first = await reconciler.EnsureAsync(Lease(), Held(), CancellationToken.None);
        Assert.IsType<WorkspaceProvisionOutcome.Unrecorded>(first);

        // The record lands on the next pass; the namespace was not created a second time because it already
        // converges. SPEC §16.8.
        controlPlane.RecordSucceeds = true;
        var second = await reconciler.EnsureAsync(Lease(), Held(), CancellationToken.None);

        Assert.IsType<WorkspaceProvisionOutcome.Provisioned>(second);

        // The first pass applied the namespace but did not record it, so the second pass re-applies the same
        // desired state (a converging no-op in the cluster) and records it. Nothing was duplicated.
        Assert.Equal(2, cluster.Applied.Count);
        Assert.All(cluster.Applied, state => Assert.Equal(AttemptWorkspaceNames.Namespace("attempt-1"), state.Namespace));
        Assert.Single(controlPlane.Recorded);
    }

    [Fact]
    public async Task AnRbacDenial_FailsClosed_RatherThanFallingBack()
    {
        var cluster = new FakeWorkspaceCluster
        {
            ApplyThrows = new WorkspaceAuthorityDeniedException("forbidden: cannot create namespaces"),
        };
        var controlPlane = new FakeWorkspaceControlPlaneClient();
        var reconciler = CreateReconciler(cluster, controlPlane);

        var outcome = await reconciler.EnsureAsync(Lease(), Held(), CancellationToken.None);

        Assert.IsType<WorkspaceProvisionOutcome.AuthorityDenied>(outcome);
        Assert.Empty(controlPlane.Recorded);
    }

    [Fact]
    public async Task ATransientFailure_IsRetried_NotTreatedAsFenced()
    {
        var cluster = new FakeWorkspaceCluster { ApplyThrows = new HttpRequestException("api unreachable") };
        var controlPlane = new FakeWorkspaceControlPlaneClient();
        var reconciler = CreateReconciler(cluster, controlPlane);

        var outcome = await reconciler.EnsureAsync(Lease(), Held(), CancellationToken.None);

        Assert.IsType<WorkspaceProvisionOutcome.Retry>(outcome);
        Assert.Empty(cluster.Applied);
    }

    [Fact]
    public async Task Cleanup_DeletesThenReportsInProgressThenSucceeded()
    {
        var cluster = new FakeWorkspaceCluster();
        var controlPlane = new FakeWorkspaceControlPlaneClient();
        controlPlane.Pending.Add(new WorkspaceCleanupWork(1, "attempt-1", "ws-attempt-1", 2));
        var cleanup = new WorkspaceCleanupService(
            cluster,
            controlPlane,
            NullLogger<WorkspaceCleanupService>.Instance);

        var reclaimed = await cleanup.CleanupAsync(10, CancellationToken.None);

        Assert.Equal(1, reclaimed);
        Assert.Equal(["ws-attempt-1"], cluster.Deleted);
        Assert.Equal(
            [CleanupStatus.InProgress, CleanupStatus.Succeeded],
            controlPlane.Reports.Select(r => r.Status));
    }

    [Fact]
    public async Task AFailedDelete_LeavesTheRunFailed_AndRetriesNextPassWithoutTouchingTheOutcome()
    {
        var cluster = new FakeWorkspaceCluster
        {
            DeleteThrows = new WorkspaceAuthorityDeniedException("forbidden: cannot delete namespaces"),
        };
        var controlPlane = new FakeWorkspaceControlPlaneClient();
        controlPlane.Pending.Add(new WorkspaceCleanupWork(1, "attempt-1", "ws-attempt-1", 2));
        var cleanup = new WorkspaceCleanupService(
            cluster,
            controlPlane,
            NullLogger<WorkspaceCleanupService>.Instance);

        var reclaimed = await cleanup.CleanupAsync(10, CancellationToken.None);

        Assert.Equal(0, reclaimed);
        Assert.Equal(
            [CleanupStatus.InProgress, CleanupStatus.Failed],
            controlPlane.Reports.Select(r => r.Status));

        // The run was never marked Succeeded, so it stays a cleanup candidate; the next pass retries it. The
        // cleanup report carries no outcome, so the run's Outcome cannot be changed by a reclaim. LC-13.
        Assert.DoesNotContain(controlPlane.Reports, r => r.Status == CleanupStatus.Succeeded);
    }

    [Fact]
    public async Task Cleanup_IsBoundedPerPass()
    {
        var cluster = new FakeWorkspaceCluster();
        var controlPlane = new FakeWorkspaceControlPlaneClient();
        for (var i = 0; i < 5; i++)
        {
            controlPlane.Pending.Add(new WorkspaceCleanupWork(i, $"attempt-{i}", $"ws-attempt-{i}", 1));
        }

        var cleanup = new WorkspaceCleanupService(
            cluster,
            controlPlane,
            NullLogger<WorkspaceCleanupService>.Instance);

        var reclaimed = await cleanup.CleanupAsync(2, CancellationToken.None);

        Assert.Equal(2, reclaimed);
        Assert.Equal(2, cluster.Deleted.Count);
    }
}
