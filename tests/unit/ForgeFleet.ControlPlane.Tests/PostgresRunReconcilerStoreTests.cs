using System.Globalization;
using ForgeFleet.Contracts.Events;
using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.ControlPlane;
using ForgeFleet.ControlPlane.AgentRuns;
using ForgeFleet.ControlPlane.GitHub;
using ForgeFleet.ControlPlane.Persistence;
using ForgeFleet.ControlPlane.Reconciliation;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// Exercises the deadline reconciler against real PostgreSQL, because the guarantees under test are the
/// database's: the row lock that makes one transition per run under two sweepers, the event row written in
/// the same commit, and the columns the transition updates. SPEC §11.2, §16.5, §20.1, ADR-0023.
/// </summary>
public sealed class PostgresRunReconcilerStoreTests(PostgresFixture fixture)
    : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    public async Task InitializeAsync()
    {
        await fixture.ResetAsync();

        // The run row references a project; these tests seed runs directly rather than through the
        // endpoint, so they seed the project the row is bound to. SPEC §10, ADR-0030.
        await using var db = await fixture.CreateDbContextAsync();
        _projectId = await TestProjects.SeedAsync(db);
        // One revision per run id this class uses, so each seeded run has its own revision. SPEC §11.1.
        await TestTasks.SeedAsync(db, _projectId, revisions: 250);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private static long _projectId;

    private async Task<ControlPlaneDbContext> CreateDbContextAsync() => await fixture.CreateDbContextAsync();

    private static PostgresRunReconcilerStore CreateStore(
        ControlPlaneDbContext db,
        ILifecycleGatewayClient? gateway = null) =>
        new(
            db,
            gateway ?? new DisabledLifecycleGatewayClient(),
            DisabledGitHubCredentialClient.Instance,
            NullLogger<PostgresRunReconcilerStore>.Instance);

    private static async Task SeedAsync(ControlPlaneDbContext db, AgentRun run, DateTimeOffset? credentialExpiresAt = null)
    {
        var record = AgentRunRecord.FromDomain(run);
        record.CredentialExpiresAt = credentialExpiresAt;

        db.AgentRuns.Add(record);
        await db.SaveChangesAsync();
    }

    private static AgentRun LiveRun(
        long runId,
        AgentRunState target = AgentRunState.Running,
        DateTimeOffset? deadline = null,
        DateTimeOffset? now = null)
    {
        var at = now ?? Now;
        var run = new AgentRun
        {
            RunId = runId,
            ProjectId = _projectId,
            TaskId = 1,
            RequirementsRevision = runId,
            RepositoryUrl = "https://github.com/acme/repo.git",
            Branch = "main",
            Instruction = "do the work",
            AgentId = "developer",
            AttemptId = $"attempt-{runId.ToString(CultureInfo.InvariantCulture)}",
            Deadline = deadline ?? at.AddHours(1),
            CreatedAt = at,
        };

        run.AdvanceLeaseEpoch();

        if (target is AgentRunState.Pending)
        {
            return run;
        }

        run.TryTransition(AgentRunState.Starting, at);

        if (target is AgentRunState.Starting)
        {
            return run;
        }

        run.TryTransition(AgentRunState.Running, at);

        if (target is AgentRunState.Finalizing)
        {
            run.TryTransition(AgentRunState.Finalizing, at);
        }

        return run;
    }

    /// <summary>
    /// A run already past every transition, with no credential expiry. Its pending cleanup also makes it a
    /// candidate, which is fine: the test's subject is what the credential revoke does, not why the run was
    /// selected. ADR-0039.
    /// </summary>
    private static AgentRun FinishedRun(long runId)
    {
        var run = LiveRun(runId, AgentRunState.Running);
        run.TryTransition(AgentRunState.Terminating, Now);
        run.TryTransition(AgentRunState.Finished, Now);
        return run;
    }

    private static async Task<AgentRunRecord> ReadAsync(ControlPlaneDbContext db, long runId) =>
        await db.AgentRuns.AsNoTracking().SingleAsync(r => r.RunId == runId);

    private static async Task<IReadOnlyList<AgentEventRecord>> EventsAsync(ControlPlaneDbContext db, long runId) =>
        await db.AgentEvents
            .AsNoTracking()
            .Where(e => e.RunId == runId)
            .OrderBy(e => e.Sequence)
            .ToListAsync();

    /// <summary>
    /// A host that cannot revoke must not clear the seal or record a revoke it did not make. The disabled client
    /// answers "nothing to withdraw", which a naive reading takes as success. Both guards are needed and removing
    /// them together fails this test: the enabled check returns before the call, and the outcome check catches the
    /// client that answered without being able to. ADR-0039.
    /// </summary>
    [Fact]
    public async Task ADisabledGitHubClient_LeavesTheSealAndRecordsNoCredentialRevoked()
    {
        await using var seed = await CreateDbContextAsync();
        await SeedAsync(seed, FinishedRun(1));

        // The seal a failed revoke left behind. The run is also a cleanup candidate (Finished, no workspace,
        // Pending cleanup), so the pass takes the changed path; what this test pins is that whichever path leads
        // to RevokeInstallationTokenAsync, a host that cannot revoke leaves the seal and writes no event.
        var record = await seed.AgentRuns.SingleAsync();
        record.GitHubTokenCiphertext = "sealed::still-live";
        record.GitHubTokenExpiresAt = Now.AddHours(1);
        await seed.SaveChangesAsync();

        await using var db = await CreateDbContextAsync();
        var store = CreateStore(db);
        await store.ReconcileAsync(Now, 100, default);

        await using var verify = await CreateDbContextAsync();
        var run = await verify.AgentRuns.SingleAsync(r => r.RunId == 1);
        Assert.Equal("sealed::still-live", run.GitHubTokenCiphertext);

        var revocations = await verify.AgentEvents
            .Where(e => e.RunId == 1 && e.Type == AgentEventNames.CredentialRevoked)
            .Select(e => e.PayloadJson)
            .ToListAsync();
        Assert.DoesNotContain(
            revocations,
            payload => payload is not null
                && payload.Contains(CredentialRevocationScopes.GitHub, StringComparison.Ordinal));
    }

    [Fact]
    public async Task ARealFinalizeWhoseGraceExpires_FinishesFailed_NotCompleted()
    {
        // The production path into Finalizing is a Finalize command, and the applier must not pre-stamp an
        // outcome: only the platform knows whether finalization completed. This drives that path rather
        // than seeding Finalizing directly, so the outcome is the one a client would actually read.
        await using var db = await CreateDbContextAsync();
        await SeedAsync(db, LiveRun(1, AgentRunState.Running));

        var commands = new PostgresAgentRunStore(
            db,
            NullLogger<PostgresAgentRunStore>.Instance,
            new DisabledLifecycleGatewayClient(),
            new LifecycleOptions { DefaultGracePeriod = TimeSpan.FromMinutes(1) });

        var finalize = new AgentCommand
        {
            CommandId = 373,
            RunId = 1,
            Sequence = 0,
            Type = AgentCommandType.Finalize,
            ActorId = "owner-1",
            IdempotencyKey = "finalize-1",
            ExpectedRunVersion = 2,
            CreatedAt = Now,
            ExpiresAt = Now.AddMinutes(5),
        };

        var submitted = await commands.SubmitAsync(finalize, _projectId, Now, default);
        Assert.IsType<CommandApplyResult.Applied>(submitted.Acceptance!.Result);
        db.ChangeTracker.Clear();

        // The grace is one minute; before it, nothing happens.
        Assert.Equal(0, await CreateStore(db).ReconcileAsync(Now.AddSeconds(30), 100, default));

        Assert.Equal(1, await CreateStore(db).ReconcileAsync(Now.AddMinutes(1), 100, default));
        db.ChangeTracker.Clear();

        var run = await ReadAsync(db, 1);
        Assert.Equal(AgentRunState.Finished, run.State);
        Assert.Equal(AgentRunOutcome.Failed, run.Outcome);
    }

    [Fact]
    public async Task ADefaultDeadlineThatHitsWhileFinalizing_FinishesLost_NotCompleted()
    {
        await using var db = await CreateDbContextAsync();
        var run = LiveRun(1, AgentRunState.Finalizing, deadline: Now.AddMinutes(10));
        run.BoundFinalizationGrace(Now, TimeSpan.FromMinutes(30));
        await SeedAsync(db, run);

        // The absolute deadline outranks the grace: the run finishes as Lost at the deadline, not 30 minutes on.
        Assert.Equal(1, await CreateStore(db).ReconcileAsync(Now.AddMinutes(10), 100, default));
        db.ChangeTracker.Clear();

        var stored = await ReadAsync(db, 1);
        Assert.Equal(AgentRunState.Finished, stored.State);
        Assert.Equal(AgentRunOutcome.Lost, stored.Outcome);
    }

    [Fact]
    public async Task AFinalizingRowWithNoGraceBound_IsSwept_NotStranded()
    {
        // A run mid-finalization when the GraceExpiresAt column arrived keeps null. The decision treats that as
        // expired, and the query must hand the row over — otherwise it is the stranding this PR removes.
        await using var db = await CreateDbContextAsync();
        await SeedAsync(db, LiveRun(1, AgentRunState.Finalizing));
        Assert.Null((await ReadAsync(db, 1)).GraceExpiresAt);

        Assert.Equal(1, await CreateStore(db).ReconcileAsync(Now, 100, default));
        db.ChangeTracker.Clear();

        var stored = await ReadAsync(db, 1);
        Assert.Equal(AgentRunState.Finished, stored.State);
        Assert.Equal(AgentRunOutcome.Failed, stored.Outcome);
    }

    [Fact]
    public async Task ARevokeBacklog_DoesNotStarveANewlyExpiredRun()
    {
        // Older finished rows awaiting a revoke outnumber the batch. The deadline work must still be selected,
        // or a Gateway outage postpones the deadline guarantee by the credential lifetime.
        await using var db = await CreateDbContextAsync();
        for (var i = 0; i < 3; i++)
        {
            var finished = LiveRun(100 + i, now: Now.AddDays(-1));
            finished.TryTransition(AgentRunState.Terminating, Now.AddDays(-1));
            finished.TryTerminate(RunTerminationReason.Deadline, Now.AddDays(-1), TimeSpan.Zero);
            finished.TryCompleteTermination(Now.AddDays(-1));
            await SeedAsync(db, finished, credentialExpiresAt: Now.AddHours(3));
        }

        await SeedAsync(db, LiveRun(200, deadline: Now.AddSeconds(-1)));

        Assert.Equal(1, await CreateStore(db).ReconcileAsync(Now, 1, default));
        db.ChangeTracker.Clear();

        Assert.Equal(AgentRunState.Finished, (await ReadAsync(db, 200L)).State);
    }

    [Fact]
    public async Task RunPastItsDeadline_ReachesFinishedAsLost_AndEmitsTheTerminalEventsInOrder()
    {
        await using var db = await CreateDbContextAsync();
        await SeedAsync(db, LiveRun(1, deadline: Now.AddSeconds(-1)));

        Assert.Equal(1, await CreateStore(db).ReconcileAsync(Now, 100, default));
        db.ChangeTracker.Clear();

        var run = await ReadAsync(db, 1);
        Assert.Equal(AgentRunState.Finished, run.State);
        Assert.Equal(AgentRunOutcome.Lost, run.Outcome);
        Assert.Equal(CleanupStatus.Succeeded, run.CleanupStatus);
        Assert.Equal(Now, run.FinishedAt);

        // The reconciler is the writer for a finished run that was never provisioned, so it must stamp the
        // instant the cleanup-lag histogram measures from. Without this a regression would leave the run
        // reporting Succeeded while its lag stayed unmeasured, and no test would notice. SPEC §16.11, LC-13.
        Assert.Equal(Now, run.CleanupCompletedAt);

        var events = await EventsAsync(db, 1);
        Assert.Equal(
            [AgentEventNames.AgentTerminated, AgentEventNames.RunFinished, AgentEventNames.CleanupCompleted],
            events.Select(e => e.Type));
        Assert.Equal([1L, 2L, 3L], events.Select(e => e.Sequence));
        Assert.All(events, e => Assert.Equal(AgentEventSource.Observed, e.Source));
    }

    [Fact]
    public async Task ASecondPass_FindsNothingToDo()
    {
        await using var db = await CreateDbContextAsync();
        await SeedAsync(db, LiveRun(1, deadline: Now.AddSeconds(-1)));

        Assert.Equal(1, await CreateStore(db).ReconcileAsync(Now, 100, default));
        db.ChangeTracker.Clear();

        var second = new PostgresRunReconcilerStore(
            new ControlPlaneDbContext(fixture.BuildOptions()),
            new DisabledLifecycleGatewayClient(),
            DisabledGitHubCredentialClient.Instance,
            NullLogger<PostgresRunReconcilerStore>.Instance);

        Assert.Equal(0, await second.ReconcileAsync(Now, 100, default));
        Assert.Equal(3, (await EventsAsync(db, 1)).Count);
    }

    [Fact]
    public async Task RunKilledWhileStarting_FinishesRatherThanStranding()
    {
        await using var db = await CreateDbContextAsync();
        await SeedAsync(db, LiveRun(1, AgentRunState.Starting));

        // A Kill arrives through the real command path while the run is still Starting: it moves the run to
        // Terminating and records Killed. The sweep must then finish it rather than leave it stranded.
        var commands = new PostgresAgentRunStore(db, NullLogger<PostgresAgentRunStore>.Instance);
        var kill = new AgentCommand
        {
            CommandId = 562,
            RunId = 1,
            Sequence = 0,
            Type = AgentCommandType.Kill,
            ActorId = "owner-1",
            IdempotencyKey = "kill-1",
            ExpectedRunVersion = 1,
            CreatedAt = Now,
            ExpiresAt = Now.AddMinutes(5),
        };
        var submitted = await commands.SubmitAsync(kill, _projectId, Now, default);
        Assert.IsType<CommandApplyResult.Applied>(submitted.Acceptance!.Result);
        db.ChangeTracker.Clear();

        await CreateStore(db).ReconcileAsync(Now, 100, default);
        db.ChangeTracker.Clear();

        var stored = await ReadAsync(db, 1);
        Assert.Equal(AgentRunState.Finished, stored.State);
        // The operator's outcome is not overwritten by the sweep.
        Assert.Equal(AgentRunOutcome.Killed, stored.Outcome);
        Assert.Contains(await EventsAsync(db, 1), e => e.Type == AgentEventNames.RunFinished);
    }

    [Fact]
    public async Task FinalizingRunPastItsGrace_IsForcedToTerminate_ThenFinishes()
    {
        await using var db = await CreateDbContextAsync();
        var run = LiveRun(1, AgentRunState.Finalizing);
        run.BoundFinalizationGrace(Now, TimeSpan.FromMinutes(1));
        await SeedAsync(db, run);

        // Before the grace, nothing happens.
        Assert.Equal(0, await CreateStore(db).ReconcileAsync(Now.AddSeconds(30), 100, default));

        // At the bound, the run is terminated and — with no checkpoint available — finished as Failed.
        Assert.Equal(1, await CreateStore(db).ReconcileAsync(Now.AddMinutes(1), 100, default));
        db.ChangeTracker.Clear();

        var stored = await ReadAsync(db, 1);
        Assert.Equal(AgentRunState.Finished, stored.State);
        Assert.Equal(AgentRunOutcome.Failed, stored.Outcome);
        Assert.Equal(RunTerminationReason.FinalizationGraceExpired, stored.TerminationReason);
    }

    [Fact]
    public async Task TwoInstancesSweepingOneRun_AdvanceItExactlyOnce()
    {
        await using var seed = await CreateDbContextAsync();
        await SeedAsync(seed, LiveRun(1, deadline: Now.AddSeconds(-1)));

        var first = new PostgresRunReconcilerStore(
            new ControlPlaneDbContext(fixture.BuildOptions()),
            new DisabledLifecycleGatewayClient(),
            DisabledGitHubCredentialClient.Instance,
            NullLogger<PostgresRunReconcilerStore>.Instance);
        var second = new PostgresRunReconcilerStore(
            new ControlPlaneDbContext(fixture.BuildOptions()),
            new DisabledLifecycleGatewayClient(),
            DisabledGitHubCredentialClient.Instance,
            NullLogger<PostgresRunReconcilerStore>.Instance);

        // A direct two-transaction race: both sweeps start together, and the row lock serializes them.
        var results = await Task.WhenAll(
            Task.Run(() => first.ReconcileAsync(Now, 100, default)),
            Task.Run(() => second.ReconcileAsync(Now, 100, default)));

        // Each pass advances the run by at most one; together they record one terminal path. The run is
        // terminal and has exactly one RunFinished, never two, whichever pass took which step.
        Assert.All(results, count => Assert.InRange(count, 0, 1));

        await using var verify = await CreateDbContextAsync();
        Assert.Single(await verify.AgentEvents.Where(e => e.RunId == 1 && e.Type == AgentEventNames.RunFinished).ToListAsync());
        Assert.Single(await verify.AgentEvents.Where(e => e.RunId == 1 && e.Type == AgentEventNames.CleanupCompleted).ToListAsync());
        Assert.Single(await verify.AgentEvents.Where(e => e.RunId == 1 && e.Type == AgentEventNames.AgentTerminated).ToListAsync());
    }

    [Fact]
    public async Task ADeadlineTermination_RevokesTheCredential_AfterTheLockIsReleased()
    {
        await using var db = await CreateDbContextAsync();
        await SeedAsync(db, LiveRun(1, deadline: Now.AddSeconds(-1)), credentialExpiresAt: Now.AddHours(3));

        var gateway = new RecordingLifecycleGatewayClient { RevokeOutcome = RevocationOutcome.Withdrawn(2) };
        await CreateStore(db, gateway).ReconcileAsync(Now, 100, default);
        db.ChangeTracker.Clear();

        Assert.Contains("revoke:attempt-1:all", gateway.Calls);

        var run = await ReadAsync(db, 1);
        Assert.Null(run.CredentialExpiresAt);
        Assert.Contains(await EventsAsync(db, 1), e => e.Type == AgentEventNames.CredentialRevoked);
    }

    [Fact]
    public async Task AnUnreachableGateway_DoesNotBlockTheTermination_AndIsRetriedNextPass()
    {
        await using var db = await CreateDbContextAsync();
        await SeedAsync(db, LiveRun(1, deadline: Now.AddSeconds(-1)), credentialExpiresAt: Now.AddHours(3));

        var gateway = new RecordingLifecycleGatewayClient { RevokeThrows = new HttpRequestException("unreachable") };
        Assert.Equal(1, await CreateStore(db, gateway).ReconcileAsync(Now, 100, default));
        db.ChangeTracker.Clear();

        // The run still ended; only the revoke is outstanding, and the recorded expiry is kept so the
        // next pass retries it rather than assuming the credential is gone.
        var run = await ReadAsync(db, 1);
        Assert.Equal(AgentRunState.Finished, run.State);
        Assert.NotNull(run.CredentialExpiresAt);

        gateway.RevokeThrows = null;
        await CreateStore(db, gateway).ReconcileAsync(Now.AddSeconds(30), 100, default);
        db.ChangeTracker.Clear();

        Assert.Null((await ReadAsync(db, 1)).CredentialExpiresAt);
    }

    [Fact]
    public async Task AnUnprovisionedFinishedRun_IsRecordedCleanWithoutADeletion()
    {
        // A run that never got a namespace (a deadline hit while it was Pending, say) has nothing to delete, so
        // the Control Plane records Pending -> InProgress -> Succeeded and the outcome is unchanged. A run with a
        // WorkspaceId is not selected here; its reclaim is the Worker's. SPEC §11.2, LC-13, ADR-0028.
        await using var db = await CreateDbContextAsync();
        var run = LiveRun(1, deadline: Now.AddSeconds(-1));
        run.TryTerminate(RunTerminationReason.Deadline, Now, TimeSpan.Zero);
        run.TryCompleteTermination(Now);
        await SeedAsync(db, run);

        Assert.Equal(1, await CreateStore(db).ReconcileAsync(Now, 100, default));
        db.ChangeTracker.Clear();

        var stored = await ReadAsync(db, 1);
        Assert.Equal(CleanupStatus.Succeeded, stored.CleanupStatus);
        Assert.Equal(AgentRunOutcome.Lost, stored.Outcome);
    }

    [Fact]
    public async Task AProvisionedFinishedRun_IsNotSwept_SoItsNamespaceIsTheWorkersToDelete()
    {
        // The Control Plane cannot delete a namespace, so it must not mark a provisioned run's cleanup done. The
        // Worker records each step through the workspace API instead. SPEC §16.8, LC-13, ADR-0028.
        await using var db = await CreateDbContextAsync();
        var run = LiveRun(1, deadline: Now.AddSeconds(-1));
        run.TryTerminate(RunTerminationReason.Deadline, Now, TimeSpan.Zero);
        run.TryCompleteTermination(Now);
        var record = AgentRunRecord.FromDomain(run);
        record.WorkspaceId = "ws-run-1";
        db.AgentRuns.Add(record);
        await db.SaveChangesAsync();

        Assert.Equal(0, await CreateStore(db).ReconcileAsync(Now, 100, default));
        db.ChangeTracker.Clear();

        var stored = await ReadAsync(db, 1);
        Assert.Equal(CleanupStatus.Pending, stored.CleanupStatus);
    }

    [Fact]
    public async Task AMaxRunsBound_LimitsOnePass_AndTheNextPassContinues()
    {
        await using var db = await CreateDbContextAsync();
        for (var i = 1; i <= 3; i++)
        {
            await SeedAsync(db, LiveRun(i, deadline: Now.AddSeconds(-1), now: Now.AddMinutes(i)));
        }

        var store = CreateStore(db);
        Assert.Equal(1, await store.ReconcileAsync(Now.AddMinutes(10), 1, default));
        Assert.Equal(1, await store.ReconcileAsync(Now.AddMinutes(10), 1, default));
        Assert.Equal(1, await store.ReconcileAsync(Now.AddMinutes(10), 1, default));
        Assert.Equal(0, await store.ReconcileAsync(Now.AddMinutes(10), 1, default));
    }
}
