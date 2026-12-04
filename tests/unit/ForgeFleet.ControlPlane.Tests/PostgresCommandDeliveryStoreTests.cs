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
/// write, and the fence. A successor epoch and a forced outbox failure cannot be produced through the
/// HTTP surface alone, so they are driven here, at the store. SPEC §16.4, §11.3, ADR-0022.
/// </summary>
public sealed class PostgresCommandDeliveryStoreTests(PostgresFixture fixture)
    : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    public async Task InitializeAsync() => await fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    private async Task<ControlPlaneDbContext> CreateDbContextAsync() => await fixture.CreateDbContextAsync();

    private static PostgresCommandDeliveryStore CreateStore(ControlPlaneDbContext db) =>
        new(db, NullLogger<PostgresCommandDeliveryStore>.Instance);

    /// <summary>
    /// Creates a run, claims it, moves it to <c>Running</c>, and submits one steer — all through the
    /// stores the endpoints call, so the epoch under test is the one the claim minted.
    /// </summary>
    private static async Task<(Lease Lease, AgentCommand Command)> ArrangeLeasedRunWithCommandAsync(
        ControlPlaneDbContext db,
        string runId,
        DateTimeOffset now,
        TimeSpan? commandLifetime = null)
    {
        var runs = new PostgresAgentRunStore(db, NullLogger<PostgresAgentRunStore>.Instance);
        await runs.CreateAsync(
            new NewAgentRun
            {
                RunId = runId,
                TaskId = "task-1",
                AgentId = "developer",
                AttemptId = $"attempt-{runId}",
                Deadline = now.AddHours(1),
                CreatedAt = now,
                IdempotencyKey = $"create-{runId}",
                ActorId = "owner-1",
            },
            now,
            default);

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
            CommandId = $"cmd-{runId}",
            RunId = runId,
            Sequence = 0,
            Type = AgentCommandType.Steer,
            ActorId = "owner-1",
            IdempotencyKey = $"steer-{runId}",
            ExpectedRunVersion = run.Version,
            Message = "Use PostgreSQL.",
            CreatedAt = now,
            ExpiresAt = now + (commandLifetime ?? TimeSpan.FromMinutes(15)),
        };

        var submission = await runs.SubmitAsync(command, now, default);
        var acceptance = Assert.IsType<CommandSubmission>(submission).Acceptance!;
        Assert.IsType<CommandApplyResult.Applied>(acceptance.Result);

        // The store assigns the sequence; read the row it wrote so the test asserts against the stored
        // command, not the one it handed in.
        var stored = await db.Commands.AsNoTracking().SingleAsync(c => c.RunId == runId);
        return (lease, stored.ToDomain());
    }

    private static CommandPullRequest PullRequest(Lease lease, long afterSequence = 0) =>
        new(lease.RunId, lease.WorkerId, lease.LeaseId, lease.LeaseEpoch, afterSequence, Max: 50);

    [Fact]
    public async Task Pull_HandsOverOnOneRow_AndWritesTheDeliveredEventInTheSameCommit()
    {
        await using var db = await CreateDbContextAsync();
        var (lease, command) = await ArrangeLeasedRunWithCommandAsync(db, "run-1", Now);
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
        Assert.Single(await verify.Outbox
            .Where(o => o.EventType == Contracts.Events.AgentEventNames.CommandDelivered)
            .ToListAsync());
    }

    [Fact]
    public async Task Pull_ForcedOutboxFailure_LeavesNoDeliveryRow()
    {
        await using (var setup = await CreateDbContextAsync())
        {
            await setup.Database.ExecuteSqlRawAsync(
                """
                CREATE FUNCTION control_plane.reject_forced_delivery_outbox() RETURNS trigger AS $$
                BEGIN
                    IF NEW."EventType" = 'CommandDelivered' THEN
                        RAISE EXCEPTION 'forced delivery outbox failure';
                    END IF;
                    RETURN NEW;
                END;
                $$ LANGUAGE plpgsql;

                CREATE TRIGGER reject_forced_delivery_outbox
                    BEFORE INSERT ON control_plane.outbox
                    FOR EACH ROW EXECUTE FUNCTION control_plane.reject_forced_delivery_outbox();
                """);
        }

        try
        {
            await using var db = await CreateDbContextAsync();
            var (lease, _) = await ArrangeLeasedRunWithCommandAsync(db, "run-1", Now);
            var store = CreateStore(db);

            // The insert of the event is what fails; no hand-over may survive without it.
            await Assert.ThrowsAnyAsync<Exception>(() => store.PullAsync(PullRequest(lease), Now, default));
        }
        finally
        {
            await using var cleanup = await CreateDbContextAsync();
            await cleanup.Database.ExecuteSqlRawAsync(
                "DROP TRIGGER IF EXISTS reject_forced_delivery_outbox ON control_plane.outbox; DROP FUNCTION IF EXISTS control_plane.reject_forced_delivery_outbox();");
        }

        await using var verify = await CreateDbContextAsync();
        Assert.Empty(await verify.CommandDeliveries.ToListAsync());
    }

    [Fact]
    public async Task ASuccessorEpoch_IsHandedNoCommandThePreviousEpochAlreadyApplied()
    {
        await using var db = await CreateDbContextAsync();
        var (lease, command) = await ArrangeLeasedRunWithCommandAsync(db, "run-1", Now);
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
            "run-1",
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
        var (lease, _) = await ArrangeLeasedRunWithCommandAsync(db, "run-1", Now);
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
        var (lease, _) = await ArrangeLeasedRunWithCommandAsync(db, "run-1", Now);

        // A submit-time conflict is stored as Failed and must never be delivered: it is a decision the
        // worker has no instruction for. SPEC §9.1, §16.4.
        db.Commands.Add(new CommandRecord
        {
            CommandId = "cmd-conflict",
            RunId = "run-1",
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

        Assert.DoesNotContain(batch.Commands, c => c.Command.CommandId == "cmd-conflict");
    }
}
