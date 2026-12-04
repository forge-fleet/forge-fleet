using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.Contracts.Tests;

/// <summary>
/// The readiness predicate is the one rule the Control Plane and the Worker must not disagree about,
/// so it is tested here rather than only through the store that uses it. SPEC §19, ADR-0025.
/// </summary>
public sealed class WorkerReadinessTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(45);

    private static Worker CreateWorker(
        WorkerState state = WorkerState.Ready,
        DateTimeOffset? lastHeartbeatAt = null) => new()
        {
            WorkerId = "worker-a",
            RegisteredAt = Now.AddHours(-2),
            LastHeartbeatAt = lastHeartbeatAt ?? Now,
            State = state,
            Capabilities = ["kubernetes"],
            EgressPolicyRevision = 7,
        };

    [Fact]
    public void AReadyWorkerInsideTheTimeout_IsReady()
    {
        var worker = CreateWorker(lastHeartbeatAt: Now.AddSeconds(-44));

        Assert.True(worker.IsReadyAt(Now, Timeout));
        Assert.Equal(WorkerReadiness.Ready, worker.ReadinessAt(Now, Timeout));
    }

    [Fact]
    public void AtTheTimeoutInstant_TheWorkerIsAlreadyStale()
    {
        // The same strict boundary a lease uses: liveness ends at the instant, not after it.
        var worker = CreateWorker(lastHeartbeatAt: Now.AddSeconds(-45));

        Assert.False(worker.IsReadyAt(Now, Timeout));
        Assert.Equal(WorkerReadiness.HeartbeatExpired, worker.ReadinessAt(Now, Timeout));
    }

    [Fact]
    public void ADrainingWorker_IsRefused_EvenWithAFreshHeartbeat()
    {
        var worker = CreateWorker(WorkerState.Draining);

        Assert.False(worker.IsReadyAt(Now, Timeout));
        Assert.Equal(WorkerReadiness.Draining, worker.ReadinessAt(Now, Timeout));
    }

    [Fact]
    public void AnUnreadyWorker_IsRefused()
    {
        var worker = CreateWorker(WorkerState.Unready);

        Assert.False(worker.IsReadyAt(Now, Timeout));
        Assert.Equal(WorkerReadiness.Unready, worker.ReadinessAt(Now, Timeout));
    }

    [Fact]
    public void TheDeclaredState_IsReportedBeforeLiveness()
    {
        // A worker that asked to drain and also aged out is still draining; "draining" is the more
        // useful answer and both refuse work.
        var worker = CreateWorker(WorkerState.Draining, Now.AddMinutes(-10));

        Assert.Equal(WorkerReadiness.Draining, worker.ReadinessAt(Now, Timeout));
    }

    [Fact]
    public void ABeat_MovesTheHeartbeat_AndNeverChangesTheState()
    {
        var draining = CreateWorker(WorkerState.Draining, Now.AddMinutes(-10));

        var beaten = draining.BeatAt(Now);

        Assert.Equal(Now, beaten.LastHeartbeatAt);
        Assert.Equal(WorkerState.Draining, beaten.State);
        Assert.Equal(draining.RegisteredAt, beaten.RegisteredAt);
    }

    [Fact]
    public void ANonPositiveTimeout_IsAProgrammingError()
    {
        var worker = CreateWorker();

        Assert.Throws<ArgumentOutOfRangeException>(() => worker.IsReadyAt(Now, TimeSpan.Zero));
    }
}
