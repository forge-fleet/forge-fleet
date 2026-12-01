using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.ControlPlane.AgentRuns;
using ForgeFleet.ControlPlane.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// Exercises the store against real PostgreSQL, because the guarantees under test are the
/// database's: the unique idempotency index, the version concurrency token, and one transaction
/// covering the run, the command, and the outbox event. SPEC §20.1.
/// </summary>
public sealed class PostgresAgentRunStoreTests(PostgresFixture fixture)
    : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    public async Task InitializeAsync() => await fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    private async Task<PostgresAgentRunStore> CreateStoreAsync()
    {
        var db = await fixture.CreateDbContextAsync();
        return new PostgresAgentRunStore(db, NullLogger<PostgresAgentRunStore>.Instance);
    }

    /// <summary>Seeds a Running run at version 2 by walking the table, then persisting it.</summary>
    private static async Task SeedRunningRunAsync(ControlPlaneDbContext db, string runId = "run-1")
    {
        var run = new AgentRun
        {
            RunId = runId,
            TaskId = "task-1",
            AgentId = "developer",
            AttemptId = "attempt-1",
            LeaseEpoch = 1,
            Deadline = Now.AddHours(1),
            CreatedAt = Now,
        };
        run.TryTransition(AgentRunState.Starting, Now);
        run.TryTransition(AgentRunState.Running, Now);

        db.AgentRuns.Add(AgentRunRecord.FromDomain(run));
        await db.SaveChangesAsync();
    }

    private static AgentCommand Command(
        AgentCommandType type,
        long expectedVersion,
        string idempotencyKey = "key-1",
        string commandId = "cmd-1") => new()
        {
            CommandId = commandId,
            RunId = "run-1",
            Sequence = 0,
            Type = type,
            ActorId = "owner-1",
            IdempotencyKey = idempotencyKey,
            ExpectedRunVersion = expectedVersion,
            CreatedAt = Now,
            ExpiresAt = Now.AddMinutes(5),
            Message = type == AgentCommandType.Steer ? "Use PostgreSQL" : null,
        };

    [Fact]
    public async Task NewCommand_IsPersisted_WithOneOutboxEvent()
    {
        await using var db = await fixture.CreateDbContextAsync();
        await SeedRunningRunAsync(db);
        var store = await CreateStoreAsync();

        var submission = await store.SubmitAsync(Command(AgentCommandType.Steer, 2), Now, default);

        Assert.Equal(CommandSubmissionStatus.Submitted, submission.Status);
        Assert.Equal(1, submission.Acceptance!.Sequence);

        await using var verify = await fixture.CreateDbContextAsync();
        Assert.Single(await verify.Commands.ToListAsync());
        Assert.Single(await verify.Outbox.ToListAsync());

        var run = await verify.AgentRuns.SingleAsync(r => r.RunId == "run-1");
        Assert.Equal(3, run.Version);
    }

    [Fact]
    public async Task DuplicateDelivery_Replays_FromTheStoredRow_WithoutAnotherCommandOrEvent()
    {
        await using var db = await fixture.CreateDbContextAsync();
        await SeedRunningRunAsync(db);
        var store = await CreateStoreAsync();

        var first = await store.SubmitAsync(Command(AgentCommandType.Steer, 2), Now, default);
        var second = await store.SubmitAsync(Command(AgentCommandType.Steer, 2), Now, default);

        Assert.Equal(first.Acceptance!.Sequence, second.Acceptance!.Sequence);
        Assert.Equal(first.Acceptance.CommandId, second.Acceptance.CommandId);

        await using var verify = await fixture.CreateDbContextAsync();
        Assert.Single(await verify.Commands.ToListAsync());
        Assert.Single(await verify.Outbox.ToListAsync());
        Assert.Equal(3, (await verify.AgentRuns.SingleAsync()).Version);
    }

    [Fact]
    public async Task StaleVersion_Conflicts_AndPersistsNothing()
    {
        await using var db = await fixture.CreateDbContextAsync();
        await SeedRunningRunAsync(db);
        var store = await CreateStoreAsync();

        var submission = await store.SubmitAsync(Command(AgentCommandType.Kill, 99), Now, default);

        Assert.Equal(
            new CommandApplyResult.Conflict(CommandConflictReason.VersionMismatch),
            submission.Acceptance!.Result);

        await using var verify = await fixture.CreateDbContextAsync();
        Assert.Empty(await verify.Commands.ToListAsync());
        Assert.Empty(await verify.Outbox.ToListAsync());
        Assert.Equal(2, (await verify.AgentRuns.SingleAsync()).Version);
    }

    [Fact]
    public async Task Rejection_IsPersistedAsRejected_WithTheReason()
    {
        await using var db = await fixture.CreateDbContextAsync();
        await SeedRunningRunAsync(db);
        var store = await CreateStoreAsync();

        var submission = await store.SubmitAsync(Command(AgentCommandType.ExtendBudget, 2), Now, default);

        Assert.Equal(
            new CommandApplyResult.Rejected(CommandRejectionReason.NotImplemented),
            submission.Acceptance!.Result);

        await using var verify = await fixture.CreateDbContextAsync();
        var command = await verify.Commands.SingleAsync();
        Assert.True(command.Rejected);
        Assert.Equal(CommandRejectionReason.NotImplemented, command.RejectionReason);
        Assert.Equal(CommandDeliveryStatus.Rejected, command.Status);
    }

    [Fact]
    public async Task TerminalCommand_PersistsTheOutcome()
    {
        await using var db = await fixture.CreateDbContextAsync();
        await SeedRunningRunAsync(db);
        var store = await CreateStoreAsync();

        await store.SubmitAsync(Command(AgentCommandType.Kill, 2), Now, default);

        await using var verify = await fixture.CreateDbContextAsync();
        var run = await verify.AgentRuns.SingleAsync();
        Assert.Equal(AgentRunState.Terminating, run.State);
        Assert.Equal(AgentRunOutcome.Killed, run.Outcome);
    }

    [Fact]
    public async Task SequenceIsPerRun_SoTwoRunsBothStartAtOne()
    {
        await using var db = await fixture.CreateDbContextAsync();
        await SeedRunningRunAsync(db, "run-1");
        await SeedRunningRunAsync(db, "run-2");
        var store = await CreateStoreAsync();

        var first = await store.SubmitAsync(Command(AgentCommandType.Steer, 2, "k1", "c1"), Now, default);

        var second = await store.SubmitAsync(
            new AgentCommand
            {
                CommandId = "c2",
                RunId = "run-2",
                Sequence = 0,
                Type = AgentCommandType.Steer,
                ActorId = "owner-1",
                IdempotencyKey = "k2",
                ExpectedRunVersion = 2,
                CreatedAt = Now,
                ExpiresAt = Now.AddMinutes(5),
            },
            Now,
            default);

        Assert.Equal(1, first.Acceptance!.Sequence);
        Assert.Equal(1, second.Acceptance!.Sequence);
    }

    [Fact]
    public async Task ConcurrentDuplicateDeliveries_CollapseToOneRow()
    {
        await using var db = await fixture.CreateDbContextAsync();
        await SeedRunningRunAsync(db);

        // Two independent contexts race the same idempotency key: the unique index must reject the
        // loser and the loser must answer as a replay rather than an error. SPEC §16.4.
        var first = await CreateStoreAsync();
        var second = await CreateStoreAsync();

        var tasks = new[]
        {
            first.SubmitAsync(Command(AgentCommandType.Steer, 2, "race-key"), Now, default),
            second.SubmitAsync(Command(AgentCommandType.Steer, 2, "race-key"), Now, default),
        };

        var results = await Task.WhenAll(tasks);

        Assert.All(results, r => Assert.Equal(CommandSubmissionStatus.Submitted, r.Status));
        Assert.Equal(results[0].Acceptance!.Sequence, results[1].Acceptance!.Sequence);

        await using var verify = await fixture.CreateDbContextAsync();
        Assert.Single(await verify.Commands.ToListAsync());
    }

    [Fact]
    public async Task UnknownRun_ReportsRunNotFound()
    {
        var store = await CreateStoreAsync();

        var submission = await store.SubmitAsync(Command(AgentCommandType.Steer, 0), Now, default);

        Assert.Equal(CommandSubmissionStatus.RunNotFound, submission.Status);
        Assert.Null(submission.Acceptance);
    }
}
