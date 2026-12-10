using System.Globalization;
using System.Text.Json;
using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.ControlPlane.AgentRuns;
using ForgeFleet.ControlPlane.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// Exercises the store against real PostgreSQL, because the guarantees under test are the
/// database's: the unique idempotency index, the version concurrency token, and one transaction
/// covering the run, the command, and the event row. SPEC §20.1, ADR-0023.
/// </summary>
public sealed class PostgresAgentRunStoreTests(PostgresFixture fixture)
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

    private async Task<PostgresAgentRunStore> CreateStoreAsync(
        DbContextOptions<ControlPlaneDbContext>? options = null,
        ILifecycleGatewayClient? gateway = null)
    {
        var db = options is null
            ? await fixture.CreateDbContextAsync()
            : new ControlPlaneDbContext(options);
        return new PostgresAgentRunStore(
            db,
            NullLogger<PostgresAgentRunStore>.Instance,
            gateway ?? new DisabledLifecycleGatewayClient(),
            new LifecycleOptions());
    }

    /// <summary>
    /// Seeds a Running run at version 2 by walking the table, then persisting it. The attempt id
    /// derives from the run id because a run is unique per attempt.
    /// </summary>
    private static async Task SeedRunningRunAsync(ControlPlaneDbContext db, long runId = 1, long taskId = 1)
    {
        var run = new AgentRun
        {
            RunId = runId,
            ProjectId = _projectId,
            TaskId = taskId,
            RequirementsRevision = 1,
            RepositoryUrl = "https://github.com/acme/repo.git",
            Branch = "main",
            Instruction = "do the work",
            AgentId = "developer",
            AttemptId = $"attempt-{runId.ToString(CultureInfo.InvariantCulture)}",
            Deadline = Now.AddHours(1),
            CreatedAt = Now,
        };
        run.AdvanceLeaseEpoch();
        run.TryTransition(AgentRunState.Starting, Now);
        run.TryTransition(AgentRunState.Running, Now);

        db.AgentRuns.Add(AgentRunRecord.FromDomain(run));
        await db.SaveChangesAsync();
    }

    private static NewAgentRun NewRun(
        string attemptId,
        string key,
        DateTimeOffset now,
        long taskId = 1,
        long requirementsRevision = 1) => new()
        {
            ProjectId = _projectId,
            TaskId = taskId,
            RequirementsRevision = requirementsRevision,
            AgentId = "developer",
            AttemptId = attemptId,
            Deadline = now.AddHours(1),
            CreatedAt = now,
            IdempotencyKey = key,
            ActorId = "owner-1",
        };

    private static AgentCommand Command(
        AgentCommandType type,
        long expectedVersion,
        string idempotencyKey = "key-1",
        long commandId = 1) => new()
        {
            CommandId = commandId,
            RunId = 1,
            Sequence = 0,
            Type = type,
            ActorId = "owner-1",
            IdempotencyKey = idempotencyKey,
            ExpectedRunVersion = expectedVersion,
            CreatedAt = Now,
            ExpiresAt = Now.AddMinutes(5),
            Message = type == AgentCommandType.Steer ? "Use PostgreSQL" : null,
        };

    private static AgentCommand BudgetCommand(
        long expectedVersion = 2,
        DateTimeOffset? expiresAt = null,
        long runId = 1) => new()
        {
            CommandId = 0,
            RunId = runId,
            Sequence = 0,
            Type = AgentCommandType.ExtendBudget,
            ActorId = "owner-1",
            IdempotencyKey = $"budget-key-{Guid.NewGuid():n}",
            ExpectedRunVersion = expectedVersion,
            CreatedAt = Now,
            ExpiresAt = expiresAt ?? Now.AddMinutes(5),
            BudgetExtension = new BudgetExtension(5_000, 3_000, 20, 3),
        };

    [Fact]
    public async Task BudgetExtension_ReusedKeyWithDifferentLimits_Conflicts_AndDoesNotReplay()
    {
        // A retry of the same request must replay; a different instruction under the same key must
        // conflict instead of reporting the earlier Applied and leaving the caller to believe the new
        // limits were accepted. The extension values are part of the intent. SPEC §16.4.
        await using var db = await fixture.CreateDbContextAsync();
        await SeedRunningRunAsync(db);
        var gateway = new RecordingLifecycleGatewayClient();
        var store = await CreateStoreAsync(gateway: gateway);

        var original = BudgetCommand();
        var first = await store.SubmitAsync(original, _projectId, Now, default);
        Assert.IsType<CommandApplyResult.Applied>(first.Acceptance!.Result);
        Assert.Single(gateway.Calls);

        var differentLimits = new AgentCommand
        {
            CommandId = 0,
            RunId = original.RunId,
            Sequence = 0,
            Type = AgentCommandType.ExtendBudget,
            ActorId = original.ActorId,
            IdempotencyKey = original.IdempotencyKey,
            ExpectedRunVersion = original.ExpectedRunVersion,
            CreatedAt = Now,
            ExpiresAt = Now.AddMinutes(5),
            BudgetExtension = new BudgetExtension(9_000, 8_000, 90, 9),
        };

        var second = await store.SubmitAsync(differentLimits, _projectId, Now, default);

        Assert.Equal(
            new CommandApplyResult.Conflict(CommandConflictReason.IdempotencyKeyReuse),
            second.Acceptance!.Result);
        // Only the first submission reached the Gateway.
        Assert.Single(gateway.Calls);
        Assert.Equal(20, gateway.LastBudgetExtension!.Value.Requests);
    }

    [Fact]
    public async Task BudgetExtension_ResubmittedWithSameLimits_Replays()
    {
        await using var db = await fixture.CreateDbContextAsync();
        await SeedRunningRunAsync(db);
        var gateway = new RecordingLifecycleGatewayClient();
        var store = await CreateStoreAsync(gateway: gateway);

        var original = BudgetCommand();
        var first = await store.SubmitAsync(original, _projectId, Now, default);
        var second = await store.SubmitAsync(original, _projectId, Now, default);

        Assert.Equal(first.Acceptance!.Sequence, second.Acceptance!.Sequence);
        Assert.IsType<CommandApplyResult.Applied>(second.Acceptance.Result);
        Assert.Single(gateway.Calls);
    }

    [Fact]
    public async Task NewCommand_IsPersisted_WithOneEvent()
    {
        await using var db = await fixture.CreateDbContextAsync();
        await SeedRunningRunAsync(db);
        var store = await CreateStoreAsync();

        var submission = await store.SubmitAsync(Command(AgentCommandType.Steer, 2), _projectId, Now, default);

        Assert.Equal(CommandSubmissionStatus.Submitted, submission.Status);
        Assert.Equal(1, submission.Acceptance!.Sequence);

        await using var verify = await fixture.CreateDbContextAsync();
        Assert.Single(await verify.Commands.ToListAsync());
        Assert.Single(await verify.AgentEvents.ToListAsync());

        var run = await verify.AgentRuns.SingleAsync(r => r.RunId == 1);
        Assert.Equal(3, run.Version);
    }

    [Fact]
    public async Task DuplicateDelivery_Replays_FromTheStoredRow_WithoutAnotherCommandOrEvent()
    {
        await using var db = await fixture.CreateDbContextAsync();
        await SeedRunningRunAsync(db);
        var store = await CreateStoreAsync();

        var first = await store.SubmitAsync(Command(AgentCommandType.Steer, 2), _projectId, Now, default);
        var second = await store.SubmitAsync(Command(AgentCommandType.Steer, 2), _projectId, Now, default);

        Assert.Equal(first.Acceptance!.Sequence, second.Acceptance!.Sequence);
        Assert.Equal(first.Acceptance.CommandId, second.Acceptance.CommandId);

        await using var verify = await fixture.CreateDbContextAsync();
        Assert.Single(await verify.Commands.ToListAsync());
        Assert.Single(await verify.AgentEvents.ToListAsync());
        Assert.Equal(3, (await verify.AgentRuns.SingleAsync()).Version);
    }

    [Fact]
    public async Task StaleVersion_Conflicts_AndPersistsNothing()
    {
        await using var db = await fixture.CreateDbContextAsync();
        await SeedRunningRunAsync(db);
        var store = await CreateStoreAsync();

        var submission = await store.SubmitAsync(Command(AgentCommandType.Kill, 99), _projectId, Now, default);

        Assert.Equal(
            new CommandApplyResult.Conflict(CommandConflictReason.VersionMismatch),
            submission.Acceptance!.Result);

        await using var verify = await fixture.CreateDbContextAsync();
        Assert.Empty(await verify.Commands.ToListAsync());
        Assert.Empty(await verify.AgentEvents.ToListAsync());
        Assert.Equal(2, (await verify.AgentRuns.SingleAsync()).Version);
    }

    [Fact]
    public async Task BudgetExtension_StaleVersionDoesNotCallGatewayOrMutateLedger()
    {
        await using var db = await fixture.CreateDbContextAsync();
        await SeedRunningRunAsync(db);
        var gateway = new RecordingLifecycleGatewayClient();
        var store = await CreateStoreAsync(gateway: gateway);

        var submission = await store.SubmitAsync(BudgetCommand(expectedVersion: 99), _projectId, Now, default);

        Assert.Equal(
            new CommandApplyResult.Conflict(CommandConflictReason.VersionMismatch),
            submission.Acceptance!.Result);
        Assert.Empty(gateway.Calls);
        await using var verify = await fixture.CreateDbContextAsync();
        Assert.Empty(await verify.Commands.ToListAsync());
        Assert.Empty(await verify.AgentEvents.ToListAsync());
        var run = await verify.AgentRuns.SingleAsync();
        Assert.Equal(2, run.Version);
        Assert.Null(run.CredentialRequestLimit);
    }

    [Fact]
    public async Task BudgetExtension_ExpiredAndWrongStateDoNotCallGateway()
    {
        await using (var expiredDb = await fixture.CreateDbContextAsync())
        {
            await SeedRunningRunAsync(expiredDb);
            var gateway = new RecordingLifecycleGatewayClient();
            var store = await CreateStoreAsync(gateway: gateway);

            var expired = await store.SubmitAsync(BudgetCommand(expiresAt: Now), _projectId, Now, default);

            Assert.Equal(
                new CommandApplyResult.Rejected(CommandRejectionReason.Expired),
                expired.Acceptance!.Result);
            Assert.Empty(gateway.Calls);
            await using var verify = await fixture.CreateDbContextAsync();
            Assert.Null((await verify.AgentRuns.SingleAsync()).CredentialRequestLimit);
        }

        await fixture.ResetAsync();
        await using (var reseed = await fixture.CreateDbContextAsync())
        {
            _projectId = await TestProjects.SeedAsync(reseed);
            await TestTasks.SeedAsync(reseed, _projectId);
        }

        await using (var wrongStateDb = await fixture.CreateDbContextAsync())
        {
            var run = new AgentRun
            {
                RunId = 1,
                ProjectId = _projectId,
                TaskId = 1,
                RequirementsRevision = 1,
                RepositoryUrl = "https://github.com/acme/repo.git",
                Branch = "main",
                Instruction = "do the work",
                AgentId = "developer",
                AttemptId = "attempt-1",
                Deadline = Now.AddHours(1),
                CreatedAt = Now,
            };
            run.AdvanceLeaseEpoch();
            run.TryTransition(AgentRunState.Starting, Now);
            run.TryTransition(AgentRunState.Running, Now);
            run.TryTransition(AgentRunState.Finalizing, Now);
            wrongStateDb.AgentRuns.Add(AgentRunRecord.FromDomain(run));
            await wrongStateDb.SaveChangesAsync();

            var gateway = new RecordingLifecycleGatewayClient();
            var store = await CreateStoreAsync(gateway: gateway);
            var wrongState = await store.SubmitAsync(BudgetCommand(expectedVersion: 3), _projectId, Now, default);

            Assert.Equal(
                new CommandApplyResult.Rejected(CommandRejectionReason.NotAcceptableInCurrentState),
                wrongState.Acceptance!.Result);
            Assert.Empty(gateway.Calls);
            await using var verify = await fixture.CreateDbContextAsync();
            Assert.Equal(3, (await verify.AgentRuns.SingleAsync()).Version);
            Assert.Null((await verify.AgentRuns.SingleAsync()).CredentialRequestLimit);
        }
    }

    [Fact]
    public async Task BudgetExtension_AcceptedPathAppliesAllLimitsAfterGatewayValidation()
    {
        await using var db = await fixture.CreateDbContextAsync();
        await SeedRunningRunAsync(db);
        var gateway = new RecordingLifecycleGatewayClient();
        var store = await CreateStoreAsync(gateway: gateway);

        var submission = await store.SubmitAsync(BudgetCommand(), _projectId, Now, default);

        Assert.IsType<CommandApplyResult.Applied>(submission.Acceptance!.Result);
        Assert.Equal(["extend:attempt-1"], gateway.Calls);
        Assert.Equal((5_000L, 3_000L, 20, 3), gateway.LastBudgetExtension);
        await using var verify = await fixture.CreateDbContextAsync();
        var run = await verify.AgentRuns.SingleAsync();
        Assert.Equal(3, run.Version);
        Assert.Equal(20, run.CredentialRequestLimit);
        Assert.Equal(3, run.CredentialMaxConcurrentRequests);
        Assert.Equal(5_000, run.CredentialInputTokenLimit);
        Assert.Equal(3_000, run.CredentialOutputTokenLimit);
    }

    [Fact]
    public async Task BudgetExtension_BelowConsumedUsageIs422DecisionWithoutRunMetadataMutation()
    {
        await using var db = await fixture.CreateDbContextAsync();
        await SeedRunningRunAsync(db);
        var gateway = new RecordingLifecycleGatewayClient
        {
            BudgetOutcome = GatewayBudgetExtensionOutcome.BelowConsumedUsage,
        };
        var store = await CreateStoreAsync(gateway: gateway);

        var submission = await store.SubmitAsync(BudgetCommand(), _projectId, Now, default);

        Assert.Equal(
            new CommandApplyResult.Rejected(CommandRejectionReason.BelowConsumedUsage),
            submission.Acceptance!.Result);
        Assert.Single(gateway.Calls);
        await using var verify = await fixture.CreateDbContextAsync();
        var run = await verify.AgentRuns.SingleAsync();
        Assert.Equal(2, run.Version);
        Assert.Null(run.CredentialRequestLimit);
        Assert.Equal(CommandRejectionReason.BelowConsumedUsage, (await verify.Commands.SingleAsync()).RejectionReason);
    }

    [Fact]
    public async Task BudgetExtension_GatewayUnavailableReturnsFailureWithoutPersistingRunChanges()
    {
        await using var db = await fixture.CreateDbContextAsync();
        await SeedRunningRunAsync(db);
        var gateway = new RecordingLifecycleGatewayClient
        {
            BudgetOutcome = GatewayBudgetExtensionOutcome.Unavailable,
        };
        var store = await CreateStoreAsync(gateway: gateway);

        var submission = await store.SubmitAsync(BudgetCommand(), _projectId, Now, default);

        Assert.Equal(CommandSubmissionStatus.GatewayFailure, submission.Status);
        Assert.Single(gateway.Calls);
        await using var verify = await fixture.CreateDbContextAsync();
        Assert.Empty(await verify.Commands.ToListAsync());
        Assert.Empty(await verify.AgentEvents.ToListAsync());
        var run = await verify.AgentRuns.SingleAsync();
        Assert.Equal(2, run.Version);
        Assert.Null(run.CredentialRequestLimit);
    }

    [Fact]
    public async Task BudgetExtension_SerializesCompetingCommandBeforeGatewayMutation()
    {
        await using var db = await fixture.CreateDbContextAsync();
        await SeedRunningRunAsync(db);

        var gatewayEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var continueGateway = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateway = new RecordingLifecycleGatewayClient
        {
            BudgetExtensionEntered = gatewayEntered,
            ContinueBudgetExtension = continueGateway,
        };
        var budgetStore = await CreateStoreAsync(gateway: gateway);
        var budgetTask = budgetStore.SubmitAsync(BudgetCommand(), _projectId, Now, default);
        Task<CommandSubmission>? competingTask = null;

        try
        {
            await gatewayEntered.Task.WaitAsync(TimeSpan.FromSeconds(30));

            var competingLockStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var competingStore = await CreateStoreAsync(
                fixture.BuildOptions(new RunLockStartedInterceptor(competingLockStarted)));
            competingTask = competingStore.SubmitAsync(
                Command(AgentCommandType.Kill, 2, "kill-after-budget", 562),
                _projectId,
Now,
                default);

            // The interceptor fires as the competing FOR UPDATE query is issued. It is now
            // contending with the budget transaction, which is deliberately held in the Gateway.
            await competingLockStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }
        finally
        {
            continueGateway.TrySetResult(true);
        }

        var budgetSubmission = await budgetTask;
        var competingSubmission = await competingTask;

        Assert.IsType<CommandApplyResult.Applied>(budgetSubmission.Acceptance!.Result);
        Assert.Equal(
            new CommandApplyResult.Conflict(CommandConflictReason.VersionMismatch),
            competingSubmission.Acceptance!.Result);
        Assert.Equal(["extend:attempt-1"], gateway.Calls);

        await using var verify = await fixture.CreateDbContextAsync();
        var run = await verify.AgentRuns.SingleAsync();
        Assert.Equal(3, run.Version);
        Assert.Equal(20, run.CredentialRequestLimit);
        Assert.Single(await verify.Commands.ToListAsync());
        Assert.Single(await verify.AgentEvents.ToListAsync());
    }

    [Fact]
    public async Task FinalizeRevokesOrdinaryCredentialAndKillRevokesAll()
    {
        await using var db = await fixture.CreateDbContextAsync();
        await SeedRunningRunAsync(db);
        var gateway = new RecordingLifecycleGatewayClient();
        var store = await CreateStoreAsync(gateway: gateway);

        var finalize = await store.SubmitAsync(Command(AgentCommandType.Finalize, 2), _projectId, Now, default);
        Assert.IsType<CommandApplyResult.Applied>(finalize.Acceptance!.Result);
        Assert.Equal(["revoke:attempt-1:Ordinary"], gateway.Calls);

        await using (var verify = await fixture.CreateDbContextAsync())
        {
            Assert.Contains(
                await verify.AgentEvents.Select(e => e.Type).ToListAsync(),
                type => type == ForgeFleet.Contracts.Events.AgentEventNames.CredentialRevoked);
        }

        await fixture.ResetAsync();
        await using (var reseed = await fixture.CreateDbContextAsync())
        {
            _projectId = await TestProjects.SeedAsync(reseed);
            await TestTasks.SeedAsync(reseed, _projectId);
        }

        await using var killDb = await fixture.CreateDbContextAsync();
        await SeedRunningRunAsync(killDb);
        var killGateway = new RecordingLifecycleGatewayClient();
        var killStore = await CreateStoreAsync(gateway: killGateway);
        var killed = await killStore.SubmitAsync(Command(AgentCommandType.Kill, 2), _projectId, Now, default);
        Assert.IsType<CommandApplyResult.Applied>(killed.Acceptance!.Result);
        Assert.Equal(["revoke:attempt-1:all"], killGateway.Calls);
    }

    [Fact]
    public async Task KillWhileFinalizingWithNothingLiveIsAccepted_NotRefused503()
    {
        // Finalize moved the run to Finalizing and revoked the ordinary scope; the finalization
        // credential is minted only on the first Finalize pull, so between those moments nothing is
        // live. A Kill must still terminate the run — it must not wait on the LLM or be refused because
        // there is nothing left to withdraw. SPEC §16.2, §9.1, ADR-0026.
        await using var db = await fixture.CreateDbContextAsync();
        await SeedRunningRunAsync(db);

        // The Gateway knows the attempt but reports zero withdrawn: the ordinary scope is already gone.
        var gateway = new RecordingLifecycleGatewayClient
        {
            RevokeOutcome = RevocationOutcome.Withdrawn(1),
        };
        var store = await CreateStoreAsync(gateway: gateway);

        var finalize = await store.SubmitAsync(Command(AgentCommandType.Finalize, 2), _projectId, Now, default);
        Assert.IsType<CommandApplyResult.Applied>(finalize.Acceptance!.Result);

        // Nothing is live now — the ordinary scope is withdrawn and the finalization credential is not
        // minted until a pull — so the Kill sees an attempt with nothing to withdraw.
        gateway.RevokeOutcome = RevocationOutcome.Withdrawn(0);

        await using var verify = await fixture.CreateDbContextAsync();
        var finalizing = await verify.AgentRuns.SingleAsync(r => r.RunId == 1);
        var kill = await store.SubmitAsync(
            Command(AgentCommandType.Kill, finalizing.Version, idempotencyKey: "kill-1", commandId: 562),
            _projectId,
Now,
            default);

        Assert.IsType<CommandApplyResult.Applied>(kill.Acceptance!.Result);

        await using var final = await fixture.CreateDbContextAsync();
        var run = await final.AgentRuns.SingleAsync(r => r.RunId == 1);
        Assert.Equal(AgentRunState.Terminating, run.State);
        Assert.Equal(AgentRunOutcome.Killed, run.Outcome);
        Assert.Equal(2, (await final.Commands.ToListAsync()).Count);
        // No successful CredentialRevoked for the Kill, because nothing was actually withdrawn then;
        // the Finalize's ordinary revoke did append one.
        Assert.Single(await final.AgentEvents
            .Where(e => e.Type == ForgeFleet.Contracts.Events.AgentEventNames.CredentialRevoked)
            .ToListAsync());
    }

    [Fact]
    public async Task FailedCredentialRevokeDoesNotPersistCommandOrSuccessfulRevocationEvent()
    {
        await using var db = await fixture.CreateDbContextAsync();
        await SeedRunningRunAsync(db);
        var gateway = new RecordingLifecycleGatewayClient { RevokeResult = false };
        var store = await CreateStoreAsync(gateway: gateway);

        var submission = await store.SubmitAsync(Command(AgentCommandType.Finalize, 2), _projectId, Now, default);

        Assert.Equal(CommandSubmissionStatus.GatewayFailure, submission.Status);
        Assert.Equal(["revoke:attempt-1:Ordinary"], gateway.Calls);
        await using var verify = await fixture.CreateDbContextAsync();
        Assert.Empty(await verify.Commands.ToListAsync());
        Assert.Empty(await verify.AgentEvents.ToListAsync());
        Assert.Equal(2, (await verify.AgentRuns.SingleAsync()).Version);
    }

    [Fact]
    public async Task Rejection_IsPersistedAsRejected_WithTheReason()
    {
        await using var db = await fixture.CreateDbContextAsync();
        await SeedRunningRunAsync(db);
        var store = await CreateStoreAsync();

        var submission = await store.SubmitAsync(Command(AgentCommandType.ExtendBudget, 2), _projectId, Now, default);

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

        await store.SubmitAsync(Command(AgentCommandType.Kill, 2), _projectId, Now, default);

        await using var verify = await fixture.CreateDbContextAsync();
        var run = await verify.AgentRuns.SingleAsync();
        Assert.Equal(AgentRunState.Terminating, run.State);
        Assert.Equal(AgentRunOutcome.Killed, run.Outcome);
    }

    [Fact]
    public async Task SequenceIsPerRun_SoTwoRunsBothStartAtOne()
    {
        await using var db = await fixture.CreateDbContextAsync();
        await SeedRunningRunAsync(db, 1);
        await SeedRunningRunAsync(db, 2, await TestTasks.SeedAsync(db, _projectId));
        var store = await CreateStoreAsync();

        var first = await store.SubmitAsync(Command(AgentCommandType.Steer, 2, "k1", 1), _projectId, Now, default);

        var second = await store.SubmitAsync(
            new AgentCommand
            {
                CommandId = 2,
                RunId = 2,
                Sequence = 0,
                Type = AgentCommandType.Steer,
                ActorId = "owner-1",
                IdempotencyKey = "k2",
                ExpectedRunVersion = 2,
                CreatedAt = Now,
                ExpiresAt = Now.AddMinutes(5),
            },
            _projectId,
Now,
            default);

        Assert.Equal(1, Assert.IsType<CommandAcceptance>(first.Acceptance).Sequence);
        Assert.Equal(1, Assert.IsType<CommandAcceptance>(second.Acceptance).Sequence);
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
            first.SubmitAsync(Command(AgentCommandType.Steer, 2, "race-key"), _projectId, Now, default),
            second.SubmitAsync(Command(AgentCommandType.Steer, 2, "race-key"), _projectId, Now, default),
        };

        var results = await Task.WhenAll(tasks);

        Assert.All(results, r => Assert.Equal(CommandSubmissionStatus.Submitted, r.Status));
        Assert.Equal(results[0].Acceptance!.Sequence, results[1].Acceptance!.Sequence);

        await using var verify = await fixture.CreateDbContextAsync();
        Assert.Single(await verify.Commands.ToListAsync());
    }

    [Fact]
    public async Task ConcurrentDistinctCommands_OneApplies_OneConflicts_AndTheRunAdvancesOnce()
    {
        await using var db = await fixture.CreateDbContextAsync();
        await SeedRunningRunAsync(db);

        // The per-run lock lets one command commit first; the other reads that committed version
        // and returns the same conflict as the optimistic-concurrency path.
        var first = await CreateStoreAsync();
        var second = await CreateStoreAsync();

        var results = await Task.WhenAll(
            first.SubmitAsync(Command(AgentCommandType.Steer, 2, "race-a", 688), _projectId, Now, default),
            second.SubmitAsync(Command(AgentCommandType.Steer, 2, "race-b", 116), _projectId, Now, default));

        Assert.Single(results, r => r.Acceptance!.Result is CommandApplyResult.Applied);
        var conflict = Assert.Single(results, r => r.Acceptance!.Result is CommandApplyResult.Conflict);
        Assert.Equal(
            new CommandApplyResult.Conflict(CommandConflictReason.VersionMismatch),
            conflict.Acceptance!.Result);

        await using var verify = await fixture.CreateDbContextAsync();
        Assert.Single(await verify.Commands.ToListAsync());
        Assert.Single(await verify.AgentEvents.ToListAsync());
        Assert.Equal(3, (await verify.AgentRuns.SingleAsync()).Version);
    }

    [Fact]
    public async Task Create_PersistsTheRunAndOneRunStartedEvent()
    {
        var store = await CreateStoreAsync();
        var now = Now;

        var result = await store.CreateAsync(
            NewRun("attempt-new", "create-key", now),
            now,
            default);

        var created = Assert.IsType<CreateRunResult.Created>(result);
        Assert.Equal(AgentRunState.Pending, created.Run.State);
        Assert.Equal(0, created.Run.Version);

        await using var verify = await fixture.CreateDbContextAsync();
        var stored = await verify.AgentRuns.SingleAsync();
        Assert.Equal(created.Run.RunId, stored.RunId);
        Assert.Equal(AgentRunState.Pending, stored.State);
        Assert.Equal("create-key", stored.CreateIdempotencyKey);

        var started = await verify.AgentEvents.SingleAsync();
        Assert.Equal(Contracts.Events.AgentEventNames.RunStarted, started.Type);
        Assert.Equal(1, started.Sequence);
        Assert.Equal(Contracts.Events.AgentEventSource.Observed, started.Source);

        // The event names the run id the row actually has, not EF's pre-insert placeholder. ADR-0023.
        var payload = JsonElement.Parse(started.PayloadJson!);
        Assert.Equal(created.Run.RunId, payload.GetProperty("runId").GetInt64());
        Assert.NotEqual(0, payload.GetProperty("runId").GetInt64());
    }

    [Fact]
    public async Task Submit_CommandEvents_CarryThePersistedCommandId_NotAPlaceholder()
    {
        // The command id is a database identity, so an event written before the insert would record 0.
        // It is drawn from the sequence up front, so CommandAccepted names the id inspection returns.
        // ADR-0023.
        var store = await CreateStoreAsync();
        await SeedRunningRunAsync(await fixture.CreateDbContextAsync());

        var submission = await store.SubmitAsync(Command(AgentCommandType.Steer, 2), _projectId, Now, default);
        var acceptance = Assert.IsType<CommandAcceptance>(submission.Acceptance);

        await using var verify = await fixture.CreateDbContextAsync();
        var accepted = await verify.AgentEvents.SingleAsync(e => e.Type == Contracts.Events.AgentEventNames.CommandAccepted);

        var payload = JsonElement.Parse(accepted.PayloadJson!);
        Assert.Equal(acceptance.CommandId, payload.GetProperty("commandId").GetInt64());
        Assert.NotEqual(0, payload.GetProperty("commandId").GetInt64());
    }

    [Fact]
    public async Task Create_Replay_ReturnsTheOriginal_AndWritesNothing()
    {
        var store = await CreateStoreAsync();
        var run = NewRun("attempt-new", "create-key", Now);

        var first = await store.CreateAsync(run, Now, default);
        var replay = await store.CreateAsync(run, Now, default);

        Assert.IsType<CreateRunResult.Created>(first);
        var replayed = Assert.IsType<CreateRunResult.Replayed>(replay);
        // The replay is the same stored row, so it carries the id the first create was assigned.
        Assert.Equal(((CreateRunResult.Created)first).Run.RunId, replayed.Run.RunId);

        await using var verify = await fixture.CreateDbContextAsync();
        Assert.Single(await verify.AgentRuns.ToListAsync());
        Assert.Single(await verify.AgentEvents.ToListAsync());
    }

    [Fact]
    public async Task Create_ReplayOfAnExpiredRun_Conflicts_AndDoesNotReviveIt()
    {
        var store = await CreateStoreAsync();
        var run = NewRun("attempt-new", "create-key", Now);

        var first = await store.CreateAsync(run, Now, default);
        Assert.IsType<CreateRunResult.Created>(first);

        // Two hours later the attempt's run is past its deadline; the replay must not revive it.
        var replay = await store.CreateAsync(run, Now.AddHours(2), default);

        var conflict = Assert.IsType<CreateRunResult.Conflicted>(replay);
        Assert.Equal(CreateRunConflictReason.ReplayOfExpiredRun, conflict.Reason);

        await using var verify = await fixture.CreateDbContextAsync();
        Assert.Equal(Now.AddHours(1), (await verify.AgentRuns.SingleAsync()).Deadline);
    }

    [Fact]
    public async Task Create_FreshRunWithAPastDeadline_IsRejected_AndWritesNothing()
    {
        var store = await CreateStoreAsync();
        var run = NewRun("attempt-new", "create-key", Now) with
        {
            Deadline = Now.AddMinutes(-1),
        };

        var result = await store.CreateAsync(run, Now, default);

        var rejected = Assert.IsType<CreateRunResult.Rejected>(result);
        Assert.Equal(CreateRunRejectionReason.DeadlineNotInFuture, rejected.Reason);

        await using var verify = await fixture.CreateDbContextAsync();
        Assert.Empty(await verify.AgentRuns.ToListAsync());
        Assert.Empty(await verify.AgentEvents.ToListAsync());
    }

    [Fact]
    public async Task Create_SecondKeyForSameAttempt_Conflicts_AndWritesNothing()
    {
        var store = await CreateStoreAsync();

        await store.CreateAsync(NewRun("attempt-new", "create-key", Now), Now, default);
        var second = await store.CreateAsync(
            NewRun("attempt-new", "different-key", Now),
            Now,
            default);

        var conflict = Assert.IsType<CreateRunResult.Conflicted>(second);
        Assert.Equal(CreateRunConflictReason.AttemptAlreadyHasRun, conflict.Reason);

        await using var verify = await fixture.CreateDbContextAsync();
        Assert.Single(await verify.AgentRuns.ToListAsync());
        Assert.Single(await verify.AgentEvents.ToListAsync());
    }

    [Fact]
    public async Task Create_ForcedEventFailure_LeavesNeitherTheRunNorTheEvent()
    {
        // A database-level failure after the run row is added is the only honest way to prove the
        // run and its event share one transaction: an endpoint-level exception could be caught before
        // anything was written. The trigger refuses the event insert for this actor only.
        await using (var setup = await fixture.CreateDbContextAsync())
        {
            await setup.Database.ExecuteSqlRawAsync(
                """
                CREATE FUNCTION control_plane.reject_forced_event() RETURNS trigger AS $$
                BEGIN
                    IF NEW."PayloadJson" LIKE '%force-event-failure%' THEN
                        RAISE EXCEPTION 'forced event failure';
                    END IF;
                    RETURN NEW;
                END;
                $$ LANGUAGE plpgsql;

                CREATE TRIGGER reject_forced_event
                    BEFORE INSERT ON control_plane.agent_events
                    FOR EACH ROW EXECUTE FUNCTION control_plane.reject_forced_event();
                """);
        }

        try
        {
            var store = await CreateStoreAsync();
            var run = NewRun("attempt-new", "create-key", Now) with
            {
                ActorId = "force-event-failure",
            };

            // The message proves the trigger fired, so the test cannot pass on an unrelated failure.
            var failure = await Assert.ThrowsAnyAsync<Exception>(() => store.CreateAsync(run, Now, default));
            Assert.Contains("forced event failure", failure.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            await using var cleanup = await fixture.CreateDbContextAsync();
            await cleanup.Database.ExecuteSqlRawAsync(
                """
                DROP TRIGGER IF EXISTS reject_forced_event ON control_plane.agent_events;
                DROP FUNCTION IF EXISTS control_plane.reject_forced_event();
                """);
        }

        await using var verify = await fixture.CreateDbContextAsync();
        Assert.Empty(await verify.AgentRuns.ToListAsync());
        Assert.Empty(await verify.AgentEvents.ToListAsync());
    }

    [Fact]
    public async Task Submit_ForcedEventFailure_LeavesNeitherTheCommandNorTheStateChange()
    {
        // The command row, the run's new version, and the event share one transaction. A database-level
        // failure on the event insert is the only honest proof: an exception thrown before the write
        // could pass while the two were still separate. SPEC §16.11, ADR-0023.
        await using (var setup = await fixture.CreateDbContextAsync())
        {
            await setup.Database.ExecuteSqlRawAsync(
                """
                CREATE FUNCTION control_plane.reject_forced_command_event() RETURNS trigger AS $$
                BEGIN
                    IF NEW."Type" = 'CommandAccepted' THEN
                        RAISE EXCEPTION 'forced command event failure';
                    END IF;
                    RETURN NEW;
                END;
                $$ LANGUAGE plpgsql;

                CREATE TRIGGER reject_forced_command_event
                    BEFORE INSERT ON control_plane.agent_events
                    FOR EACH ROW EXECUTE FUNCTION control_plane.reject_forced_command_event();
                """);
        }

        try
        {
            await using var db = await fixture.CreateDbContextAsync();
            await SeedRunningRunAsync(db);
            var store = await CreateStoreAsync();

            var failure = await Assert.ThrowsAnyAsync<Exception>(
                () => store.SubmitAsync(Command(AgentCommandType.Steer, 2), _projectId, Now, default));
            Assert.Contains("forced command event failure", failure.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            await using var cleanup = await fixture.CreateDbContextAsync();
            await cleanup.Database.ExecuteSqlRawAsync(
                """
                DROP TRIGGER IF EXISTS reject_forced_command_event ON control_plane.agent_events;
                DROP FUNCTION IF EXISTS control_plane.reject_forced_command_event();
                """);
        }

        await using var verify = await fixture.CreateDbContextAsync();
        Assert.Empty(await verify.Commands.ToListAsync());
        Assert.Empty(await verify.AgentEvents.ToListAsync());
        Assert.Equal(2, (await verify.AgentRuns.SingleAsync()).Version);
    }

    [Fact]
    public async Task Find_ReturnsThePersistedRun_OrNull()
    {
        var store = await CreateStoreAsync();
        var created = Assert.IsType<CreateRunResult.Created>(
            await store.CreateAsync(NewRun("attempt-new", "create-key", Now), Now, default));

        var found = await store.FindAsync(created.Run.RunId, _projectId, CancellationToken.None);
        Assert.NotNull(found);
        Assert.Equal("attempt-new", found.AttemptId);

        // A different project cannot see it: the project predicate is part of the lookup. ADR-0030.
        Assert.Null(await store.FindAsync(created.Run.RunId, _projectId + 1, CancellationToken.None));
    }

    [Fact]
    public async Task UnknownRun_ReportsRunNotFound()
    {
        var store = await CreateStoreAsync();

        var submission = await store.SubmitAsync(Command(AgentCommandType.Steer, 0), _projectId, Now, default);

        Assert.Equal(CommandSubmissionStatus.RunNotFound, submission.Status);
        Assert.Null(submission.Acceptance);
    }

    [Fact]
    public async Task List_ReturnsOnlyTheProjectsRuns_InRunIdOrder()
    {
        var store = await CreateStoreAsync();
        await store.CreateAsync(NewRun("attempt-a", "key-a", Now), Now, default);
        await using (var taskDb = await fixture.CreateDbContextAsync())
        {
            var taskId = await TestTasks.SeedAsync(taskDb, _projectId);
            await store.CreateAsync(NewRun("attempt-b", "key-b", Now, taskId), Now, default);
        }

        var page = await store.ListAsync(
            new AgentRunListQuery(_projectId, null, null, null, null, null, null, 50),
            CancellationToken.None);

        Assert.Equal(2, page.Runs.Count);
        Assert.True(page.Runs[0].RunId > page.Runs[1].RunId, "newest first");
        Assert.False(page.HasMore);

        // Another project sees none of them: the project predicate is in the query. ADR-0030.
        var other = await store.ListAsync(
            new AgentRunListQuery(_projectId + 1, null, null, null, null, null, null, 50),
            CancellationToken.None);
        Assert.Empty(other.Runs);
    }

    [Fact]
    public async Task List_QueryPlan_UsesTheProjectRunIndex_NotASequentialScan()
    {
        // Enough rows that the planner has a real choice: a handful of rows makes a sequential scan
        // genuinely cheaper, so a small table would not prove the index is the one the list gets.
        await using (var seed = await fixture.CreateDbContextAsync())
        {
            var taskId = await TestTasks.SeedAsync(seed, _projectId, revisions: 400);
            for (var i = 0; i < 400; i++)
            {
                seed.AgentRuns.Add(new AgentRunRecord
                {
                    ProjectId = _projectId,
                    TaskId = taskId,
                    RequirementsRevision = i + 1,
                    RepositoryUrl = TestTasks.RepositoryUrl,
                    Branch = TestTasks.Branch,
                    Instruction = TestTasks.Instruction,
                    AgentId = "developer",
                    AttemptId = $"attempt-seed-{i.ToString(CultureInfo.InvariantCulture)}",
                    State = AgentRunState.Pending,
                    CleanupStatus = CleanupStatus.Pending,
                    Deadline = Now.AddHours(1),
                    CreatedAt = Now,
                });
            }

            await seed.SaveChangesAsync();
        }

        var interceptor = new CapturingCommandInterceptor();
        var store = await CreateStoreAsync(fixture.BuildOptions(interceptor));

        var page = await store.ListAsync(
            new AgentRunListQuery(_projectId, null, null, null, null, null, null, 50),
            CancellationToken.None);
        Assert.Equal(50, page.Runs.Count);

        Assert.NotNull(interceptor.LastSql);

        // Explain the exact SQL the list sent, with its own parameters, so the plan is the one paging
        // would get. A sequential scan over the whole table is the failure this guards against: the
        // composite index exists precisely so paging does not sort or scan. SPEC §12.3, ADR-0032.
        var plan = await ExplainAsync(interceptor.LastSql, interceptor.LastParameters);

        Assert.Contains("IX_agent_runs_ProjectId_RunId", plan, StringComparison.Ordinal);
        Assert.DoesNotContain("Seq Scan on agent_runs", plan, StringComparison.Ordinal);
    }

    private async Task<string> ExplainAsync(string sql, IReadOnlyList<System.Data.Common.DbParameter> parameters)
    {
        await using var connection = new Npgsql.NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();

        await using var command = connection.CreateCommand();
        // EXPLAIN ANALYZE with buffers forces the plan and shows which index was used.
        command.CommandText = $"EXPLAIN (ANALYZE, BUFFERS, FORMAT TEXT) {sql}";
        foreach (var parameter in parameters)
        {
            command.Parameters.Add(parameter);
        }

        var lines = new System.Text.StringBuilder();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            lines.AppendLine(reader.GetString(0));
        }

        return lines.ToString();
    }
}
