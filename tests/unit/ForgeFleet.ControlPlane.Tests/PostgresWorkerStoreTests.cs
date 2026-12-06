using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.ControlPlane.Persistence;
using ForgeFleet.ControlPlane.Workers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// Exercises worker registration against real PostgreSQL, because the guarantees under test are the
/// database's: the row is unique by worker id so a restart refreshes rather than duplicates, each
/// write is one transaction, and readiness is read from the row rather than from process memory — a
/// second Control Plane instance must reach the same verdict. SPEC §10, §19, ADR-0025.
/// </summary>
public sealed class PostgresWorkerStoreTests(PostgresFixture fixture)
    : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    public async Task InitializeAsync() => await fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    private async Task<ControlPlaneDbContext> CreateDbContextAsync() => await fixture.CreateDbContextAsync();

    private PostgresWorkerStore CreateStore(ControlPlaneDbContext? db = null, TimeSpan? timeout = null) =>
        new(
            db ?? new ControlPlaneDbContext(fixture.BuildOptions()),
            Options.Create(new WorkerOptions { HeartbeatTimeout = timeout ?? TimeSpan.FromSeconds(45) }));

    private static WorkerRegistration Ready(params string[] capabilities) => new()
    {
        State = WorkerState.Ready,
        Capabilities = capabilities,
    };

    [Fact]
    public async Task Register_CreatesTheRow_AndReportsItCreated()
    {
        var store = CreateStore();

        var (worker, created) = await store.RegisterAsync("worker-a", Ready("kubernetes", "buildkit"), Now, default);

        Assert.True(created);
        Assert.Equal("worker-a", worker.WorkerId);
        Assert.Equal(Now, worker.RegisteredAt);
        Assert.Equal(Now, worker.LastHeartbeatAt);
        Assert.Equal(WorkerState.Ready, worker.State);
        Assert.Equal(["kubernetes", "buildkit"], worker.Capabilities);

        await using var verify = await CreateDbContextAsync();
        var row = await verify.Workers.SingleAsync();
        Assert.Equal(["kubernetes", "buildkit"], row.Capabilities);
    }

    [Fact]
    public async Task Register_IsIdempotent_AndKeepsTheOriginalRegistrationInstant()
    {
        var store = CreateStore();
        await store.RegisterAsync("worker-a", Ready("kubernetes"), Now, default);

        var later = Now.AddHours(1);
        var (worker, created) = await store.RegisterAsync("worker-a", Ready("kubernetes", "buildkit"), later, default);

        // A restart is the same worker: the row is refreshed, not duplicated, and its first appearance
        // is preserved so the identity's age is honest. ADR-0025.
        Assert.False(created);
        Assert.Equal(Now, worker.RegisteredAt);
        Assert.Equal(later, worker.LastHeartbeatAt);
        Assert.Equal(["kubernetes", "buildkit"], worker.Capabilities);

        await using var verify = await CreateDbContextAsync();
        Assert.Equal(1, await verify.Workers.CountAsync());
    }

    [Fact]
    public async Task Register_AsDraining_ReportsDraining_AndAFreshRegistrationCanClearIt()
    {
        var store = CreateStore();
        var (draining, _) = await store.RegisterAsync(
            "worker-a",
            new WorkerRegistration { State = WorkerState.Draining },
            Now,
            default);

        Assert.Equal(WorkerState.Draining, draining.State);
        Assert.Equal(WorkerReadiness.Draining, await store.ReadinessAsync("worker-a", Now, default));

        // Registration is the only path back to Ready, which is why a shutdown drains and never beats.
        var (ready, _) = await store.RegisterAsync("worker-a", Ready(), Now.AddSeconds(1), default);
        Assert.Equal(WorkerState.Ready, ready.State);
    }

    [Fact]
    public async Task TwoRacingFirstRegistrations_LeaveOneRow_AndBothSucceed()
    {
        // The barrier holds both saves until each has read "no row", so this is genuinely the
        // duplicate-insert race rather than one registration simply following the other.
        var barrier = new WorkerRegistrationRaceBarrier(participants: 2);
        var first = CreateStore(new ControlPlaneDbContext(fixture.BuildOptions(barrier)));
        var second = CreateStore(new ControlPlaneDbContext(fixture.BuildOptions(barrier)));

        var results = await Task.WhenAll(
            first.RegisterAsync("worker-a", Ready("kubernetes"), Now, default),
            second.RegisterAsync("worker-a", Ready("kubernetes"), Now.AddSeconds(1), default));

        // Both saw no row and both inserted; the unique key makes one lose, and the retry refreshes the
        // winner. Exactly one row, and neither caller gets an exception. ADR-0025.
        Assert.Single(results, r => r.Created);

        await using var verify = await CreateDbContextAsync();
        Assert.Equal(1, await verify.Workers.CountAsync());
    }

    [Fact]
    public async Task AnUnreadyVerdict_IsSticky_AgainstBothARefreshAndABeat()
    {
        // Seed a platform verdict directly: nothing in the API produces Unready yet, which is exactly
        // why the clearing rule must be pinned at the store rather than through an endpoint.
        await using (var seed = await CreateDbContextAsync())
        {
            seed.Workers.Add(new WorkerRecord
            {
                WorkerId = "worker-a",
                RegisteredAt = Now,
                LastHeartbeatAt = Now,
                State = WorkerState.Unready,
                Capabilities = [],
            });
            await seed.SaveChangesAsync();
        }

        var store = CreateStore();
        var (refreshed, created) = await store.RegisterAsync("worker-a", Ready("kubernetes"), Now.AddSeconds(1), default);

        // A worker's own registration must not erase the platform's refusal, or the gate it was refused
        // by is one request away from being lifted by the refused party. ADR-0025.
        Assert.False(created);
        Assert.Equal(WorkerState.Unready, refreshed.State);
        Assert.Equal(Now.AddSeconds(1), refreshed.LastHeartbeatAt);

        var beaten = await store.HeartbeatAsync("worker-a", Now.AddSeconds(2), default);
        Assert.Equal(WorkerState.Unready, beaten!.State);
        Assert.Equal(WorkerReadiness.Unready, await store.ReadinessAsync("worker-a", Now.AddSeconds(2), default));
    }

    [Fact]
    public async Task ARefresh_TakesTheRowLock_SoItsReadCannotGoStale()
    {
        await using (var seed = await CreateDbContextAsync())
        {
            seed.Workers.Add(new WorkerRecord
            {
                WorkerId = "worker-a",
                RegisteredAt = Now,
                LastHeartbeatAt = Now,
                State = WorkerState.Ready,
                Capabilities = [],
            });
            await seed.SaveChangesAsync();
        }

        // Hold the row in another transaction. A registration that read without FOR UPDATE would read
        // the (uncommitted-invisible, but lock-free) row and reach its own save, blocking only there —
        // too late to notice the concurrent verdict. A registration that locks cannot get past its read
        // at all, so its save interceptor is never reached. That is the property that stops a verdict
        // being decided from a stale state. ADR-0025.
        await using var holder = await CreateDbContextAsync();
        await using var held = await holder.Database.BeginTransactionAsync();
        await holder.Database.ExecuteSqlRawAsync(
            """SELECT 1 FROM control_plane.workers WHERE "WorkerId" = 'worker-a' FOR UPDATE""");

        var pause = new PauseBeforeWorkerSaveInterceptor();
        var store = new PostgresWorkerStore(
            new ControlPlaneDbContext(fixture.BuildOptions(pause)),
            Options.Create(new WorkerOptions { HeartbeatTimeout = TimeSpan.FromSeconds(45) }));

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var registration = Task.Run(() => store.RegisterAsync("worker-a", Ready(), Now.AddSeconds(1), timeout.Token));

        using var probe = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        var reachedSave = await Task.WhenAny(pause.Reached, Task.Delay(Timeout.InfiniteTimeSpan, probe.Token)) == pause.Reached;

        await held.RollbackAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => registration);

        Assert.False(reachedSave, "The registration read a locked row without waiting for it, so its read is not serialized.");
    }

    [Fact]
    public async Task Heartbeat_IsNotRegistered_WhenTheWorkerNeverRegistered()
    {
        var store = CreateStore();

        var result = await store.HeartbeatAsync("worker-missing", Now, default);

        // A heartbeat must not invent an identity: the loop re-registers, and a claim stays refused
        // until it does. SPEC §19, ADR-0025.
        Assert.Null(result);
        Assert.Equal(WorkerReadiness.NotRegistered, await store.ReadinessAsync("worker-missing", Now, default));
    }

    [Fact]
    public async Task Heartbeat_MovesLiveness_ButDoesNotClearDraining()
    {
        var store = CreateStore();
        await store.RegisterAsync("worker-a", new WorkerRegistration { State = WorkerState.Draining }, Now, default);

        var beaten = await store.HeartbeatAsync("worker-a", Now.AddSeconds(15), default);

        Assert.NotNull(beaten);
        Assert.Equal(Now.AddSeconds(15), beaten.LastHeartbeatAt);
        Assert.Equal(WorkerState.Draining, beaten.State);
    }

    [Fact]
    public async Task Readiness_TurnsStale_OnceTheHeartbeatTimeoutPasses()
    {
        var store = CreateStore();
        await store.RegisterAsync("worker-a", Ready(), Now, default);

        Assert.Equal(WorkerReadiness.Ready, await store.ReadinessAsync("worker-a", Now.AddSeconds(44), default));
        Assert.Equal(
            WorkerReadiness.HeartbeatExpired,
            await store.ReadinessAsync("worker-a", Now.AddSeconds(45), default));
    }

    [Fact]
    public async Task Readiness_IsReadFromTheDatabase_SoASecondInstanceReachesTheSameVerdict()
    {
        var first = CreateStore();
        await first.RegisterAsync("worker-a", Ready(), Now, default);

        // A different context is a stand-in for a second Control Plane instance: nothing about readiness
        // may live in the process that wrote the row. SPEC §7, §19, ADR-0025.
        var second = CreateStore();
        Assert.Equal(WorkerReadiness.Ready, await second.ReadinessAsync("worker-a", Now, default));
    }

    [Fact]
    public async Task Deregister_TombstonesTheRow_AndIsIdempotent()
    {
        var store = CreateStore();
        await store.RegisterAsync("worker-a", Ready(), Now, default);

        await store.DeregisterAsync("worker-a", Now.AddSeconds(1), default);
        await store.DeregisterAsync("worker-a", Now.AddSeconds(2), default);

        // The row survives as a tombstone so a verdict can outlive it, but it is not registered.
        await using var verify = await CreateDbContextAsync();
        var row = await verify.Workers.SingleAsync();
        Assert.Equal(Now.AddSeconds(1), row.DeregisteredAt);

        var second = CreateStore();
        Assert.Equal(WorkerReadiness.NotRegistered, await second.ReadinessAsync("worker-a", Now, default));
    }

    [Fact]
    public async Task DeregisteringAnUnreadyWorker_ThenRegistering_CannotLiftTheVerdict()
    {
        await using (var seed = await CreateDbContextAsync())
        {
            seed.Workers.Add(new WorkerRecord
            {
                WorkerId = "worker-a",
                RegisteredAt = Now,
                LastHeartbeatAt = Now,
                State = WorkerState.Unready,
                Capabilities = [],
            });
            await seed.SaveChangesAsync();
        }

        var store = CreateStore();
        await store.DeregisterAsync("worker-a", Now.AddSeconds(1), default);

        // A graceful stop deletes the registration and the next start registers again. If that cycle
        // could reset the state, the party the gate refused would lift it with DELETE + PUT. ADR-0025.
        var (revived, created) = await store.RegisterAsync("worker-a", Ready(), Now.AddSeconds(2), default);

        Assert.True(created);
        Assert.Equal(WorkerState.Unready, revived.State);
        Assert.Equal(WorkerReadiness.Unready, await store.ReadinessAsync("worker-a", Now.AddSeconds(2), default));

        await using var verify = await CreateDbContextAsync();
        var row = await verify.Workers.SingleAsync();
        Assert.Null(row.DeregisteredAt);
        Assert.Equal(WorkerState.Unready, row.State);
    }

    [Fact]
    public async Task DeregisteringAReadyWorker_ThenRegistering_ClearsTheTombstoneAndIsReady()
    {
        var store = CreateStore();
        await store.RegisterAsync("worker-a", Ready(), Now, default);
        await store.DeregisterAsync("worker-a", Now.AddSeconds(1), default);

        var (revived, _) = await store.RegisterAsync("worker-a", Ready(), Now.AddSeconds(2), default);

        Assert.Equal(WorkerState.Ready, revived.State);
        Assert.Equal(Now, revived.RegisteredAt);
        Assert.Equal(WorkerReadiness.Ready, await store.ReadinessAsync("worker-a", Now.AddSeconds(2), default));
    }

    [Fact]
    public async Task ATombstonedWorker_IsNotHeartbeated()
    {
        var store = CreateStore();
        await store.RegisterAsync("worker-a", Ready(), Now, default);
        await store.DeregisterAsync("worker-a", Now.AddSeconds(1), default);

        Assert.Null(await store.HeartbeatAsync("worker-a", Now.AddSeconds(2), default));
    }

    [Fact]
    public async Task ARegistration_DoesNotWriteAnAgentEvent()
    {
        var store = CreateStore();
        await store.RegisterAsync("worker-a", Ready(), Now, default);

        // The event log is a per-run ordered stream (ADR-0023); a worker belongs to no run, so
        // registration adds nothing to it. This pins the recorded gap so a later change states itself.
        await using var verify = await CreateDbContextAsync();
        Assert.Empty(await verify.AgentEvents.ToListAsync());
    }

    [Fact]
    public async Task List_ComputesReadinessPerRow_AndFiltersOnTheVerdict()
    {
        var store = CreateStore();
        await store.RegisterAsync("worker-ready", Ready("kubernetes"), Now, default);
        await store.RegisterAsync("worker-draining", new WorkerRegistration { State = WorkerState.Draining }, Now, default);
        // Registered and last beaten well before the others, so its row alone is past the timeout at Now.
        await store.RegisterAsync("worker-stale", Ready(), Now.AddSeconds(-100), default);

        var all = await store.ListAsync(readiness: null, Now.AddSeconds(1), default);

        // Ordered by worker id; the verdict is decided per row rather than by one fleet-wide guess.
        Assert.Equal(["worker-draining", "worker-ready", "worker-stale"], all.Select(w => w.WorkerId));
        Assert.Equal(WorkerReadiness.Draining, all[0].Readiness);
        Assert.Equal(WorkerReadiness.Ready, all[1].Readiness);
        Assert.Equal(WorkerReadiness.HeartbeatExpired, all[2].Readiness);

        var ready = await store.ListAsync(WorkerReadiness.Ready, Now.AddSeconds(1), default);
        Assert.Equal("worker-ready", Assert.Single(ready).WorkerId);

        var expired = await store.ListAsync(WorkerReadiness.HeartbeatExpired, Now.AddSeconds(1), default);
        Assert.Equal("worker-stale", Assert.Single(expired).WorkerId);
    }

    [Fact]
    public async Task List_OmitsATombstonedWorker_AndRefusesNotRegistered()
    {
        var store = CreateStore();
        await store.RegisterAsync("worker-live", Ready(), Now, default);
        await store.RegisterAsync("worker-gone", Ready(), Now, default);
        await store.DeregisterAsync("worker-gone", Now.AddSeconds(1), default);

        // A tombstone is what carries a platform verdict, not a registered worker: readiness says
        // NotRegistered for it, so a list that showed it would report a worker no claim could serve.
        var listed = await store.ListAsync(readiness: null, Now.AddSeconds(2), default);
        Assert.Equal("worker-live", Assert.Single(listed).WorkerId);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => store.ListAsync(WorkerReadiness.NotRegistered, Now, default));
    }
}
