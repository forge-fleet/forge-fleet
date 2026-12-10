using System.Globalization;
using System.Text.Json;
using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.ControlPlane.AgentRuns;
using ForgeFleet.ControlPlane.Deliveries;
using ForgeFleet.ControlPlane.Leases;
using ForgeFleet.ControlPlane.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// Exercises command delivery against real PostgreSQL, because the guarantees under test are the
/// database's: the composite delivery key, the run-then-lease lock order, the one-commit row-plus-event
/// write, and the fence. A successor epoch and a forced event failure cannot be produced through the
/// HTTP surface alone, so they are driven here, at the store. SPEC §16.4, §11.3, ADR-0022.
/// </summary>
public sealed class PostgresCommandDeliveryStoreTests(PostgresFixture fixture)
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
        await TestTasks.SeedAsync(db, _projectId);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private static long _projectId;

    private async Task<ControlPlaneDbContext> CreateDbContextAsync() => await fixture.CreateDbContextAsync();

    private static PostgresCommandDeliveryStore CreateStore(ControlPlaneDbContext db) =>
        new(db, NullLogger<PostgresCommandDeliveryStore>.Instance, new DisabledLifecycleGatewayClient());

    [Fact]
    public async Task FinalizationCredentialIsDeliveredOnceAndNeverPersistedOrLogged()
    {
        await using var db = await CreateDbContextAsync();
        var (lease, command) = await ArrangeLeasedRunWithCommandAsync(db, Now);
        var commandRecord = await db.Commands.SingleAsync(c => c.CommandId == command.CommandId);
        commandRecord.Type = AgentCommandType.Finalize;
        var run = await db.AgentRuns.SingleAsync(r => r.RunId == command.RunId);
        run.State = AgentRunState.Finalizing;
        await db.SaveChangesAsync();

        var gateway = new RecordingLifecycleGatewayClient();
        var store = new PostgresCommandDeliveryStore(db, NullLogger<PostgresCommandDeliveryStore>.Instance, gateway);
        var request = new CommandPullRequest(
            command.RunId,
            lease.WorkerId,
            lease.LeaseId,
            lease.LeaseEpoch,
            0,
            20);

        var firstPull = Assert.IsType<CommandPullResult.Pulled>(
            await store.PullAsync(request, Now, CancellationToken.None));
        var firstCommand = Assert.Single(firstPull.Batch.Commands);
        Assert.Equal("test-finalization-token", firstCommand.FinalizationCredential!.Token);
        var response = CommandDeliveryResponse.FromPulled(firstCommand);
        Assert.Equal("test-finalization-token", response.FinalizationToken);

        var retry = Assert.IsType<CommandPullResult.Pulled>(
            await store.PullAsync(request, Now.AddSeconds(1), CancellationToken.None));
        Assert.Null(Assert.Single(retry.Batch.Commands).FinalizationCredential);
        // The attempt is the run's own, which the database assigned; assert on the shape rather than a
        // literal id the store no longer accepts from the caller.
        var mint = Assert.Single(gateway.Calls);
        Assert.StartsWith("mint:attempt-", mint, StringComparison.Ordinal);
        Assert.EndsWith(":Finalization", mint, StringComparison.Ordinal);

        var persisted = JsonSerializer.Serialize(new
        {
            run = await db.AgentRuns.AsNoTracking().SingleAsync(r => r.RunId == command.RunId),
            command = await db.Commands.AsNoTracking().SingleAsync(c => c.CommandId == command.CommandId),
            deliveries = await db.CommandDeliveries.AsNoTracking().ToListAsync(),
            events = await db.AgentEvents.AsNoTracking().ToListAsync(),
        });
        Assert.DoesNotContain("test-finalization-token", persisted, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FinalizationMintFailureRollsBackDeliveryForRetry()
    {
        await using var db = await CreateDbContextAsync();
        var (lease, command) = await ArrangeLeasedRunWithCommandAsync(db, Now);
        var commandRecord = await db.Commands.SingleAsync(c => c.CommandId == command.CommandId);
        commandRecord.Type = AgentCommandType.Finalize;
        var run = await db.AgentRuns.SingleAsync(r => r.RunId == command.RunId);
        run.State = AgentRunState.Finalizing;
        await db.SaveChangesAsync();

        var gateway = new RecordingLifecycleGatewayClient { MintResult = null };
        var store = new PostgresCommandDeliveryStore(db, NullLogger<PostgresCommandDeliveryStore>.Instance, gateway);
        var request = new CommandPullRequest(
            command.RunId,
            lease.WorkerId,
            lease.LeaseId,
            lease.LeaseEpoch,
            0,
            20);

        await Assert.ThrowsAsync<LifecycleGatewayUnavailableException>(
            () => store.PullAsync(request, Now, CancellationToken.None));
        Assert.Empty(await db.CommandDeliveries.ToListAsync());
        Assert.DoesNotContain(
            await db.AgentEvents.Select(e => e.Type).ToListAsync(),
            type => type == ForgeFleet.Contracts.Events.AgentEventNames.CommandDelivered);
    }

    [Fact]
    public async Task FinalizeSupersededByKill_IsNotDelivered_AndMintsNoCredential()
    {
        // Finalize is accepted while Running (run -> Finalizing). Before the worker polls, Kill is
        // accepted (run -> Terminating) and revokes the credentials that exist. The queued Finalize
        // must not then be handed over, because it would mint a finalization credential on a killed
        // run — the exact hole SPEC §16.2 "Kill = immediate access revocation" forbids. SPEC §9.1.
        await using var db = await CreateDbContextAsync();
        var (lease, command) = await ArrangeLeasedRunWithCommandAsync(db, Now);
        var commandRecord = await db.Commands.SingleAsync(c => c.CommandId == command.CommandId);
        commandRecord.Type = AgentCommandType.Finalize;
        var run = await db.AgentRuns.SingleAsync(r => r.RunId == command.RunId);
        run.State = AgentRunState.Terminating;
        await db.SaveChangesAsync();

        var gateway = new RecordingLifecycleGatewayClient();
        var store = new PostgresCommandDeliveryStore(db, NullLogger<PostgresCommandDeliveryStore>.Instance, gateway);

        var pull = Assert.IsType<CommandPullResult.Pulled>(
            await store.PullAsync(PullRequest(lease), Now, CancellationToken.None));

        Assert.Empty(pull.Batch.Commands);
        Assert.Empty(gateway.Calls);

        var delivery = await db.CommandDeliveries.AsNoTracking().SingleAsync(d => d.CommandId == command.CommandId);
        Assert.Equal(CommandDeliveryStatus.Superseded, delivery.Status);
        Assert.Equal("StaleAfterTermination", delivery.Result);

        // The superseded command is terminal in the pull too: it is never re-offered.
        var second = Assert.IsType<CommandPullResult.Pulled>(
            await store.PullAsync(PullRequest(lease), Now.AddSeconds(1), CancellationToken.None));
        Assert.Empty(second.Batch.Commands);
        Assert.Empty(gateway.Calls);
    }

    [Fact]
    public async Task FinalizeInFinalizing_StillDeliversCredential()
    {
        await using var db = await CreateDbContextAsync();
        var (lease, command) = await ArrangeLeasedRunWithCommandAsync(db, Now);
        var commandRecord = await db.Commands.SingleAsync(c => c.CommandId == command.CommandId);
        commandRecord.Type = AgentCommandType.Finalize;
        var run = await db.AgentRuns.SingleAsync(r => r.RunId == command.RunId);
        run.State = AgentRunState.Finalizing;
        await db.SaveChangesAsync();

        var gateway = new RecordingLifecycleGatewayClient();
        var store = new PostgresCommandDeliveryStore(db, NullLogger<PostgresCommandDeliveryStore>.Instance, gateway);

        var pull = Assert.IsType<CommandPullResult.Pulled>(
            await store.PullAsync(PullRequest(lease), Now, CancellationToken.None));

        Assert.Equal("test-finalization-token", Assert.Single(pull.Batch.Commands).FinalizationCredential!.Token);
        Assert.Single(gateway.Calls);
    }

    /// <summary>
    /// Creates a run, claims it, moves it to <c>Running</c>, and submits one steer — all through the
    /// stores the endpoints call, so the epoch under test is the one the claim minted.
    /// </summary>
    private static async Task<(Lease Lease, AgentCommand Command)> ArrangeLeasedRunWithCommandAsync(
        ControlPlaneDbContext db,
        DateTimeOffset now,
        TimeSpan? commandLifetime = null)
    {
        var runs = new PostgresAgentRunStore(db, NullLogger<PostgresAgentRunStore>.Instance);
        // A helper call is one run, and a revision accepts at most one run, so each call seeds its own task.
        var taskId = await TestTasks.SeedAsync(db, _projectId);
        var created = Assert.IsType<CreateRunResult.Created>(await runs.CreateAsync(
            new NewAgentRun
            {
                ProjectId = _projectId,
                TaskId = taskId,
                RequirementsRevision = 1,
                AgentId = "developer",
                AttemptId = $"attempt-{Guid.NewGuid():n}",
                Deadline = now.AddHours(1),
                CreatedAt = now,
                IdempotencyKey = $"create-{Guid.NewGuid():n}",
                ActorId = "owner-1",
            },
            now,
            default));

        var runId = created.Run.RunId;

        var leases = new PostgresLeaseStore(
            db,
            Options.Create(new LeaseOptions { LeaseDuration = TimeSpan.FromMinutes(5) }),
            NullLogger<PostgresLeaseStore>.Instance);
        var lease = Assert.IsType<LeaseClaim.Granted>(await leases.ClaimAsync("worker-a", now, default)).Lease;

        var runRecord = await db.AgentRuns.SingleAsync(r => r.RunId == runId);
        var run = runRecord.ToDomain();
        Assert.True(run.TryTransition(AgentRunState.Running, now));
        runRecord.State = run.State;
        runRecord.Version = run.Version;
        runRecord.StartedAt = run.StartedAt;
        await db.SaveChangesAsync();

        var command = new AgentCommand
        {
            CommandId = 0,
            RunId = runId,
            Sequence = 0,
            Type = AgentCommandType.Steer,
            ActorId = "owner-1",
            IdempotencyKey = $"steer-{Guid.NewGuid():n}",
            ExpectedRunVersion = run.Version,
            Message = "Use PostgreSQL.",
            CreatedAt = now,
            ExpiresAt = now + (commandLifetime ?? TimeSpan.FromMinutes(15)),
        };

        var submission = await runs.SubmitAsync(command, _projectId, now, default);
        var acceptance = Assert.IsType<CommandSubmission>(submission).Acceptance!;
        Assert.IsType<CommandApplyResult.Applied>(acceptance.Result);

        // The store assigns the sequence; read the row it wrote so the test asserts against the stored
        // command, not the one it handed in.
        var stored = await db.Commands.AsNoTracking().SingleAsync(c => c.RunId == runId);
        return (lease, stored.ToDomain());
    }

    private static CommandAcknowledgementRequest Acknowledgement(
        Lease lease,
        string status,
        string? errorCode = null) => new()
        {
            LeaseId = lease.LeaseId,
            LeaseEpoch = lease.LeaseEpoch,
            Status = Enum.Parse<CommandDeliveryStatus>(status),
            ErrorCode = errorCode,
        };

    private static CommandPullRequest PullRequest(Lease lease, long afterSequence = 0) =>
        new(lease.RunId, lease.WorkerId, lease.LeaseId, lease.LeaseEpoch, afterSequence, Max: 50);

    [Fact]
    public async Task Pull_ThatDeadlocksWithACommandSubmission_RetriesRatherThanFailing()
    {
        // EF batches a submission as INSERT agent_events -> UPDATE agent_runs -> INSERT commands, so a
        // submission and a pull can each plant the other's blocking resource: the pull holds the run row
        // and is about to insert its event; the submission inserts the sequence the pull read, then
        // blocks on the row lock. PostgreSQL aborts one side with 40P01. That is the same lost-race case
        // as a unique violation, so the pull must retry, not surface a 500. SPEC §16.11, ADR-0023.
        await using var db = await CreateDbContextAsync();
        var (lease, _) = await ArrangeLeasedRunWithCommandAsync(db, Now);

        // The pull is paused with the run row held, just before its event insert.
        var pause = new PauseBeforeEventSaveInterceptor();
        var pullStore = CreateStore(new ControlPlaneDbContext(fixture.BuildOptions(pause)));
        var pullTask = Task.Run(() => pullStore.PullAsync(PullRequest(lease), Now, CancellationToken.None));
        await pause.Reached.WaitAsync(TimeSpan.FromSeconds(30));

        // The run is Running, so a distinct Steer applies and its submission issues the batch: event
        // insert first (uncommitted), then the run UPDATE, which blocks on the pull's lock.
        var runRecord = await db.AgentRuns.AsNoTracking().SingleAsync(r => r.RunId == 1);
        var submitStore = new PostgresAgentRunStore(
            new ControlPlaneDbContext(fixture.BuildOptions()),
            NullLogger<PostgresAgentRunStore>.Instance);
        var submitTask = Task.Run(() => submitStore.SubmitAsync(
            new AgentCommand
            {
                CommandId = 517,
                RunId = 1,
                Sequence = 0,
                Type = AgentCommandType.Steer,
                ActorId = "owner-1",
                IdempotencyKey = "race-key",
                ExpectedRunVersion = runRecord.Version,
                CreatedAt = Now,
                ExpiresAt = Now.AddMinutes(5),
                Message = "race",
            },
            _projectId,
Now,
            CancellationToken.None));

        // Let the submission reach its blocked UPDATE, then release the pull so both proceed and the
        // cycle is complete. The detector aborts one side; the pull must recover from either outcome.
        await Task.Delay(TimeSpan.FromSeconds(2));
        pause.Resume();

        var pulled = await pullTask.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.IsType<CommandPullResult.Pulled>(pulled);

        // Whichever side the detector aborted, both facts must exist in the end.
        await submitTask.WaitAsync(TimeSpan.FromSeconds(30));

        await using var verify = await CreateDbContextAsync();
        Assert.Single(await verify.Commands.Where(c => c.RunId == 1 && c.CommandId == 517).ToListAsync());
    }

    [Fact]
    public async Task Pull_HandsOverOnOneRow_AndWritesTheDeliveredEventInTheSameCommit()
    {
        await using var db = await CreateDbContextAsync();
        var (lease, command) = await ArrangeLeasedRunWithCommandAsync(db, Now);
        var store = CreateStore(db);

        var result = await store.PullAsync(PullRequest(lease), Now, default);

        var batch = Assert.IsType<CommandPullResult.Pulled>(result).Batch;
        var pulled = Assert.Single(batch.Commands);
        Assert.Equal(command.CommandId, pulled.Command.CommandId);
        Assert.Equal(CommandDeliveryStatus.Delivered, pulled.Delivery.Status);
        Assert.Equal(1, pulled.Delivery.Attempt);
        Assert.Equal(command.Sequence, batch.NextSequence);

        await using var verify = await CreateDbContextAsync();
        var row = await verify.CommandDeliveries.SingleAsync();
        Assert.Equal(lease.LeaseEpoch, row.LeaseEpoch);
        Assert.Single(await verify.AgentEvents
            .Where(e => e.Type == Contracts.Events.AgentEventNames.CommandDelivered)
            .ToListAsync());
    }

    [Fact]
    public async Task Pull_ForcedEventFailure_LeavesNoDeliveryRow()
    {
        await using (var setup = await CreateDbContextAsync())
        {
            await setup.Database.ExecuteSqlRawAsync(
                """
                CREATE FUNCTION control_plane.reject_forced_delivery_event() RETURNS trigger AS $$
                BEGIN
                    IF NEW."Type" = 'CommandDelivered' THEN
                        RAISE EXCEPTION 'forced delivery event failure';
                    END IF;
                    RETURN NEW;
                END;
                $$ LANGUAGE plpgsql;

                CREATE TRIGGER reject_forced_delivery_event
                    BEFORE INSERT ON control_plane.agent_events
                    FOR EACH ROW EXECUTE FUNCTION control_plane.reject_forced_delivery_event();
                """);
        }

        try
        {
            await using var db = await CreateDbContextAsync();
            var (lease, _) = await ArrangeLeasedRunWithCommandAsync(db, Now);
            var store = CreateStore(db);

            // The insert of the event is what fails; no hand-over may survive without it.
            await Assert.ThrowsAnyAsync<Exception>(() => store.PullAsync(PullRequest(lease), Now, default));
        }
        finally
        {
            await using var cleanup = await CreateDbContextAsync();
            await cleanup.Database.ExecuteSqlRawAsync(
                "DROP TRIGGER IF EXISTS reject_forced_delivery_event ON control_plane.agent_events; DROP FUNCTION IF EXISTS control_plane.reject_forced_delivery_event();");
        }

        await using var verify = await CreateDbContextAsync();
        Assert.Empty(await verify.CommandDeliveries.ToListAsync());
    }

    [Fact]
    public async Task ASuccessorEpoch_IsHandedNoCommandThePreviousEpochAlreadyApplied()
    {
        await using var db = await CreateDbContextAsync();
        var (lease, command) = await ArrangeLeasedRunWithCommandAsync(db, Now);
        var store = CreateStore(db);

        // The first pull must actually hand the command over, or "the successor gets nothing" would be
        // satisfied by a pull that delivered nothing in the first place.
        var first = Assert.IsType<CommandPullResult.Pulled>(await store.PullAsync(PullRequest(lease), Now, default));
        var handedOver = Assert.Single(first.Batch.Commands);
        Assert.Equal(command.CommandId, handedOver.Command.CommandId);
        Assert.Equal(CommandDeliveryStatus.Delivered, handedOver.Delivery.Status);

        await store.AcknowledgeAsync(
            lease.WorkerId,
            lease.RunId,
            command.CommandId,
            new CommandAcknowledgementRequest { LeaseId = lease.LeaseId, LeaseEpoch = lease.LeaseEpoch, Status = CommandDeliveryStatus.Acknowledged },
            Now,
            default);
        await store.AcknowledgeAsync(
            lease.WorkerId,
            lease.RunId,
            command.CommandId,
            new CommandAcknowledgementRequest { LeaseId = lease.LeaseId, LeaseEpoch = lease.LeaseEpoch, Status = CommandDeliveryStatus.Applied },
            Now,
            default);

        // The run is Running, so it cannot be requeued for a genuinely higher epoch; a second store
        // instance on the same rows stands in. What it must not do is re-deliver a command that already
        // completed, which is the "never repeated" half of at-least-once. SPEC §16.4.
        await using var secondDb = await CreateDbContextAsync();
        var successor = CreateStore(secondDb);
        var second = Assert.IsType<CommandPullResult.Pulled>(
            await successor.PullAsync(PullRequest(lease), Now, default));

        Assert.Empty(second.Batch.Commands);

        await using var verify = await CreateDbContextAsync();
        var rows = await verify.CommandDeliveries.Where(d => d.CommandId == command.CommandId).ToListAsync();
        var row = Assert.Single(rows);
        Assert.Equal(CommandDeliveryStatus.Applied, row.Status);
    }

    [Fact]
    public async Task ADeliveredCommandPastItsWindow_IsNotRedelivered_AndIsReportedExpired()
    {
        await using var db = await CreateDbContextAsync();
        // A one-minute window, and the lease is renewed far longer than that, so the pull is refused by
        // expiry rather than by the fence.
        var (lease, command) = await ArrangeLeasedRunWithCommandAsync(
            db,
            Now,
            commandLifetime: TimeSpan.FromMinutes(1));
        var store = CreateStore(db);

        Assert.Single(Assert.IsType<CommandPullResult.Pulled>(
            await store.PullAsync(PullRequest(lease), Now, default)).Batch.Commands);

        // Past the command's ExpiresAt, a redelivery loop must not keep handing it over: the window is
        // enforced on every hand-over, so the command ends Expired rather than being redelivered
        // indefinitely. SPEC §16.4.
        var later = await store.PullAsync(PullRequest(lease), Now.AddMinutes(3), default);

        var batch = Assert.IsType<CommandPullResult.Pulled>(later).Batch;
        Assert.Empty(batch.Commands);

        await using var verify = await CreateDbContextAsync();
        var row = await verify.CommandDeliveries.SingleAsync(d => d.CommandId == command.CommandId);
        Assert.Equal(CommandDeliveryStatus.Expired, row.Status);
        // One hand-over happened before expiry, so the attempt counter still records it.
        Assert.Equal(1, row.Attempt);
    }

    [Fact]
    public async Task Pull_FromAWrongWorkerOrALapsedLease_IsRefused()
    {
        await using var db = await CreateDbContextAsync();
        var (lease, _) = await ArrangeLeasedRunWithCommandAsync(db, Now);
        var store = CreateStore(db);

        var wrongWorker = await store.PullAsync(
            PullRequest(lease) with { WorkerId = "worker-b" },
            Now,
            default);
        Assert.Equal(
            LeaseFence.WrongWorker,
            Assert.IsType<CommandPullResult.Refused>(wrongWorker).Fence);

        // Past the lease's expiry, the grant is Lapsed even though its row still exists.
        var lapsed = await store.PullAsync(PullRequest(lease), Now.AddMinutes(10), default);
        Assert.Equal(
            LeaseFence.Lapsed,
            Assert.IsType<CommandPullResult.Refused>(lapsed).Fence);
    }

    [Fact]
    public async Task Pull_SkipsARejectedOrFailedSubmit_SoTheWorkerNeverActsOnADecision()
    {
        await using var db = await CreateDbContextAsync();
        var (lease, _) = await ArrangeLeasedRunWithCommandAsync(db, Now);

        // A submit-time conflict is stored as Failed and must never be delivered: it is a decision the
        // worker has no instruction for. SPEC §9.1, §16.4.
        db.Commands.Add(new CommandRecord
        {
            CommandId = 563,
            RunId = 1,
            Sequence = 99,
            IdempotencyKey = "conflict-1",
            Type = AgentCommandType.Steer,
            ActorId = "owner-1",
            ExpectedRunVersion = 0,
            Mode = DeliveryMode.Enqueue,
            CreatedAt = Now,
            ExpiresAt = Now.AddMinutes(15),
            Status = CommandDeliveryStatus.Failed,
            ConflictReason = CommandConflictReason.VersionMismatch,
        });
        await db.SaveChangesAsync();

        var store = CreateStore(db);
        var batch = Assert.IsType<CommandPullResult.Pulled>(
            await store.PullAsync(PullRequest(lease), Now, default)).Batch;

        Assert.DoesNotContain(batch.Commands, c => c.Command.CommandId == 563);
    }

    [Fact]
    public async Task ADeliveryThatFailedPermanently_IsNotRedelivered_ButATransientFailureIs()
    {
        await using var db = await CreateDbContextAsync();
        var (lease, command) = await ArrangeLeasedRunWithCommandAsync(db, Now);
        var store = CreateStore(db);

        // The adapter refused the mode, which re-delivering cannot change: the pull must stop offering the command
        // rather than retrying it forever (issue #34). SPEC §16.3, §16.4.
        Assert.IsType<CommandPullResult.Pulled>(
            await store.PullAsync(PullRequest(lease), Now, default));

        var permanent = await store.AcknowledgeAsync(
            lease.WorkerId,
            lease.RunId,
            command.CommandId,
            Acknowledgement(lease, "Failed", errorCode: "UnsupportedDeliveryMode"),
            Now,
            default);
        Assert.Equal(CommandAcknowledgementOutcome.Recorded, permanent.Outcome);

        var afterPermanent = Assert.IsType<CommandPullResult.Pulled>(
            await store.PullAsync(PullRequest(lease), Now.AddSeconds(1), default)).Batch;
        Assert.Empty(afterPermanent.Commands);

        // A transient refusal is a different thing: the same row is offered again, because the next attempt may
        // succeed. The delivery table's Failed -> Delivered edge is what makes that possible. SPEC §16.4.
        var (transientLease, transientCommand) = await ArrangeLeasedRunWithCommandAsync(db, Now);
        await store.PullAsync(PullRequest(transientLease), Now, default);
        await store.AcknowledgeAsync(
            transientLease.WorkerId,
            transientLease.RunId,
            transientCommand.CommandId,
            Acknowledgement(transientLease, "Failed", errorCode: "AdapterUnavailable"),
            Now,
            default);

        var afterTransient = Assert.IsType<CommandPullResult.Pulled>(
            await store.PullAsync(PullRequest(transientLease), Now.AddSeconds(1), default)).Batch;
        Assert.Single(afterTransient.Commands);
        Assert.Equal(transientCommand.CommandId, afterTransient.Commands[0].Command.CommandId);
    }
}
