using ForgeFleet.Contracts.Audit;
using ForgeFleet.Contracts.Events;
using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.ControlPlane.Events;
using ForgeFleet.ControlPlane.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// Exercises event retention against real PostgreSQL. The guarantees under test are the database's:
/// a bounded, lock-safe delete that leaves survivors' sequences untouched, and a marker that keeps a
/// later append above a deleted number. SPEC §19, ADR-0023, ADR-0042.
/// </summary>
public sealed class PostgresEventRetentionStoreTests(PostgresFixture fixture)
    : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Window = TimeSpan.FromDays(30);

    private static long _projectId;

    public async Task InitializeAsync()
    {
        await fixture.ResetAsync();

        await using var db = await fixture.CreateDbContextAsync();
        _projectId = await TestProjects.SeedAsync(db);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private Task<ControlPlaneDbContext> CreateDbContextAsync() => fixture.CreateDbContextAsync();

    /// <summary>
    /// Seeds one run in the chosen state. A finished run carries the <c>FinishedAt</c> the sweep filters
    /// on; a live run carries none, which is how "never prune an in-flight run" is proved.
    /// </summary>
    private static async Task<long> SeedRunAsync(
        ControlPlaneDbContext db,
        AgentRunState state,
        DateTimeOffset? finishedAt,
        string attemptId)
    {
        var taskId = await TestTasks.SeedAsync(db, _projectId);
        var run = new AgentRunRecord
        {
            ProjectId = _projectId,
            TaskId = taskId,
            RequirementsRevision = 1,
            RepositoryUrl = "https://github.com/acme/repo.git",
            Branch = "main",
            Instruction = "do the work",
            AgentId = "developer",
            AttemptId = attemptId,
            State = state,
            FinishedAt = finishedAt,
            Deadline = Now.AddHours(1),
            CreatedAt = Now.AddHours(-2),
        };

        db.AgentRuns.Add(run);
        await db.SaveChangesAsync();
        return run.RunId;
    }

    private static void AddEvents(
        ControlPlaneDbContext db,
        long runId,
        params (long Sequence, string Type)[] events)
    {
        foreach (var (sequence, type) in events)
        {
            db.AgentEvents.Add(new AgentEventRecord
            {
                RunId = runId,
                Sequence = sequence,
                Type = type,
                Source = AgentEventSource.Observed,
                OccurredAt = Now.AddMinutes(sequence),
            });
        }

        db.SaveChanges();
    }

    private static EventRetentionOptions Options(int maxEvents = 1000) => new()
    {
        Window = Window,
        Interval = TimeSpan.FromHours(1),
        MaxEventsPerPass = maxEvents,
        ExemptEventTypes = [AgentEventNames.CredentialRevoked],
    };

    [Fact]
    public async Task TheJob_DeletesOnlyExpiredFinishedRunsEvents_AndRecordsThePrunedHighWaterMark()
    {
        long expiredRunId;
        long recentRunId;
        long liveRunId;

        await using (var db = await CreateDbContextAsync())
        {
            expiredRunId = await SeedRunAsync(db, AgentRunState.Finished, Now.AddDays(-40), "attempt-expired");
            recentRunId = await SeedRunAsync(db, AgentRunState.Finished, Now.AddDays(-1), "attempt-recent");
            liveRunId = await SeedRunAsync(db, AgentRunState.Running, finishedAt: null, "attempt-live");

            AddEvents(db, expiredRunId,
                (1, AgentEventNames.RunStarted),
                (2, AgentEventNames.CommandAccepted));
            AddEvents(db, recentRunId, (1, AgentEventNames.RunStarted));
            AddEvents(db, liveRunId, (1, AgentEventNames.RunStarted));
        }

        await using (var db = await CreateDbContextAsync())
        {
            var store = new PostgresEventRetentionStore(db);
            await using var provider = BuildProvider(store);
            var service = new EventRetentionService(
                provider.GetRequiredService<IServiceScopeFactory>(),
                Options(),
                new MutableTimeProvider(Now),
                NullLogger<EventRetentionService>.Instance);

            Assert.Equal(1, await service.RunPassAsync(CancellationToken.None));
        }

        await using var verify = await CreateDbContextAsync();
        Assert.Empty(await verify.AgentEvents.Where(e => e.RunId == expiredRunId).ToListAsync());
        Assert.Single(await verify.AgentEvents.Where(e => e.RunId == recentRunId).ToListAsync());
        Assert.Single(await verify.AgentEvents.Where(e => e.RunId == liveRunId).ToListAsync());

        var expiredRun = await verify.AgentRuns.SingleAsync(r => r.RunId == expiredRunId);
        Assert.Equal(2, expiredRun.EventHistoryPrunedThroughSequence);

        Assert.Null((await verify.AgentRuns.SingleAsync(r => r.RunId == recentRunId)).EventHistoryPrunedThroughSequence);
        Assert.Null((await verify.AgentRuns.SingleAsync(r => r.RunId == liveRunId)).EventHistoryPrunedThroughSequence);
    }

    [Fact]
    public async Task TheExceptionList_KeepsASecurityEvent_AndAuditRows_WhileDeletingItsPeers()
    {
        long runId;

        await using (var db = await CreateDbContextAsync())
        {
            runId = await SeedRunAsync(db, AgentRunState.Finished, Now.AddDays(-40), "attempt-exempt");
            AddEvents(db, runId,
                (1, AgentEventNames.RunStarted),
                (2, AgentEventNames.CredentialRevoked),
                (3, AgentEventNames.RunFinished));

            db.AuditEvents.Add(new AuditEventRecord
            {
                ProjectId = _projectId,
                ActorId = "operator-test",
                Capability = "steer",
                Decision = AuditDecision.Allowed,
                RunId = runId,
                Reason = AuditDecisionReason.CapabilityGranted,
                OccurredAt = Now.AddDays(-40),
            });
            await db.SaveChangesAsync();
        }

        await using (var db = await CreateDbContextAsync())
        {
            var store = new PostgresEventRetentionStore(db);
            await store.PruneExpiredAsync(
                Now - Window,
                [AgentEventNames.CredentialRevoked],
                1000,
                CancellationToken.None);
        }

        await using var verify = await CreateDbContextAsync();
        var survivor = Assert.Single(await verify.AgentEvents.Where(e => e.RunId == runId).ToListAsync());
        Assert.Equal(2, survivor.Sequence);
        Assert.Equal(AgentEventNames.CredentialRevoked, survivor.Type);

        var run = await verify.AgentRuns.SingleAsync(r => r.RunId == runId);
        Assert.Equal(3, run.EventHistoryPrunedThroughSequence);

        // Audit rows are a different table and outlive the event history they describe. SPEC §10, ADR-0034.
        Assert.Single(await verify.AuditEvents.Where(a => a.RunId == runId).ToListAsync());
    }

    [Fact]
    public async Task ASweep_IsBoundedPerPass_AndContinuesWhereThePreviousPassStopped()
    {
        long runId;

        await using (var db = await CreateDbContextAsync())
        {
            runId = await SeedRunAsync(db, AgentRunState.Finished, Now.AddDays(-40), "attempt-bounded");
            AddEvents(db, runId,
                (1, AgentEventNames.RunStarted),
                (2, AgentEventNames.CommandAccepted),
                (3, AgentEventNames.CommandDelivered),
                (4, AgentEventNames.CommandApplied),
                (5, AgentEventNames.RunFinished));
        }

        await using var first = await CreateDbContextAsync();
        var firstStore = new PostgresEventRetentionStore(first);
        Assert.Equal(1, await firstStore.PruneExpiredAsync(Now - Window, [], 2, CancellationToken.None));

        await using (var verify = await CreateDbContextAsync())
        {
            Assert.Equal(3, await verify.AgentEvents.CountAsync(e => e.RunId == runId));
            Assert.Equal(2, (await verify.AgentRuns.SingleAsync(r => r.RunId == runId)).EventHistoryPrunedThroughSequence);
        }

        await using var second = await CreateDbContextAsync();
        var secondStore = new PostgresEventRetentionStore(second);
        Assert.Equal(1, await secondStore.PruneExpiredAsync(Now - Window, [], 2, CancellationToken.None));

        await using (var verify = await CreateDbContextAsync())
        {
            Assert.Single(await verify.AgentEvents.Where(e => e.RunId == runId).ToListAsync());
            Assert.Equal(4, (await verify.AgentRuns.SingleAsync(r => r.RunId == runId)).EventHistoryPrunedThroughSequence);
        }

        await using var third = await CreateDbContextAsync();
        Assert.Equal(1, await new PostgresEventRetentionStore(third).PruneExpiredAsync(Now - Window, [], 2, CancellationToken.None));

        await using (var verify = await CreateDbContextAsync())
        {
            Assert.Empty(await verify.AgentEvents.Where(e => e.RunId == runId).ToListAsync());
            Assert.Equal(5, (await verify.AgentRuns.SingleAsync(r => r.RunId == runId)).EventHistoryPrunedThroughSequence);
        }

        // Nothing expired remains, so a further pass is a no-op rather than an error.
        await using var fourth = await CreateDbContextAsync();
        Assert.Equal(0, await new PostgresEventRetentionStore(fourth).PruneExpiredAsync(Now - Window, [], 2, CancellationToken.None));
    }

    [Fact]
    public async Task TwoInstances_PruneTheSameExpiredRun_WithoutDeletingEachOthersRowsTwice()
    {
        long runId;

        await using (var db = await CreateDbContextAsync())
        {
            runId = await SeedRunAsync(db, AgentRunState.Finished, Now.AddDays(-40), "attempt-race");
            AddEvents(db, runId,
                (1, AgentEventNames.RunStarted),
                (2, AgentEventNames.CommandAccepted),
                (3, AgentEventNames.CommandDelivered),
                (4, AgentEventNames.CommandApplied),
                (5, AgentEventNames.RunFinished),
                (6, AgentEventNames.CleanupCompleted));
        }

        await using var first = await CreateDbContextAsync();
        await using var second = await CreateDbContextAsync();

        await Task.WhenAll(
            new PostgresEventRetentionStore(first).PruneExpiredAsync(Now - Window, [], 1000, CancellationToken.None),
            new PostgresEventRetentionStore(second).PruneExpiredAsync(Now - Window, [], 1000, CancellationToken.None));

        await using var verify = await CreateDbContextAsync();
        Assert.Empty(await verify.AgentEvents.Where(e => e.RunId == runId).ToListAsync());
        Assert.Equal(6, (await verify.AgentRuns.SingleAsync(r => r.RunId == runId)).EventHistoryPrunedThroughSequence);
    }

    [Fact]
    public async Task NextSequence_StaysAboveThePrunedHighWaterMark_AfterEveryEventIsDeleted()
    {
        long runId;

        await using (var db = await CreateDbContextAsync())
        {
            runId = await SeedRunAsync(db, AgentRunState.Finished, Now.AddDays(-40), "attempt-next");
            AddEvents(db, runId,
                (1, AgentEventNames.RunStarted),
                (2, AgentEventNames.CommandAccepted),
                (3, AgentEventNames.RunFinished));
        }

        await using (var db = await CreateDbContextAsync())
        {
            await new PostgresEventRetentionStore(db).PruneExpiredAsync(
                Now - Window,
                [],
                1000,
                CancellationToken.None);
        }

        await using var verify = await CreateDbContextAsync();
        Assert.Equal(4, await AgentEventLog.NextSequenceAsync(verify, runId, CancellationToken.None));
    }

    private static ServiceProvider BuildProvider(IEventRetentionStore store)
    {
        var services = new ServiceCollection();
        services.AddSingleton(store);
        return services.BuildServiceProvider();
    }
}
