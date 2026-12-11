namespace ForgeFleet.Contracts.Tests;

using ForgeFleet.Contracts.Lifecycle;

public sealed class AgentCommandApplierTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly TimeSpan DefaultGrace = TimeSpan.FromSeconds(120);

    private readonly Decisions decisions = new();

    /// <summary>
    /// Stands in for the command table: it remembers decisions the way a store would, so the
    /// tests exercise the applier's contract (read a prior decision, return a new one) rather
    /// than hiding history inside <see cref="AgentRun"/>.
    /// </summary>
    private sealed class Decisions
    {
        private readonly Dictionary<long, CommandDecision> _byCommandId = [];
        private readonly Dictionary<string, CommandDecision> _byKey = new(StringComparer.Ordinal);

        public IReadOnlyCollection<CommandDecision> All => _byCommandId.Values;

        public CommandDecision? Find(AgentCommand command)
        {
            if (_byCommandId.TryGetValue(command.CommandId, out var byId))
            {
                return byId;
            }

            return _byKey.TryGetValue(command.IdempotencyKey, out var byKey) ? byKey : null;
        }

        public void Add(AgentCommand command, CommandApplyResult result)
        {
            var decision = new CommandDecision(command, result);
            _byCommandId[command.CommandId] = decision;
            _byKey[command.IdempotencyKey] = decision;
        }

        /// <summary>
        /// Apply, then record a non-conflict the way the real store does. Returns the result.
        /// </summary>
        public CommandApplyResult Apply(AgentRun run, AgentCommand command, DateTimeOffset now)
        {
            var result = AgentCommandApplier.Apply(run, command, Find(command), now, DefaultGrace);
            if (result is not CommandApplyResult.Conflict)
            {
                Add(command, result);
            }

            return result;
        }
    }

    private static AgentRun CreateRun(AgentRunState state = AgentRunState.Running)
    {
        var run = new AgentRun
        {
            RunId = 1,
            ProjectId = 1,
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

        if (state == AgentRunState.Pending)
        {
            return run;
        }

        // Walk the real state machine so the applier is never tested against a run the platform
        // could not actually produce, and the version matches what the walk costs.
        foreach (var step in PathTo(state))
        {
            Assert.True(run.TryTransition(step, Now));
        }

        return run;
    }

    private static IEnumerable<AgentRunState> PathTo(AgentRunState state) => state switch
    {
        AgentRunState.Starting => [AgentRunState.Starting],
        AgentRunState.Running => [AgentRunState.Starting, AgentRunState.Running],
        AgentRunState.Pausing => [AgentRunState.Starting, AgentRunState.Running, AgentRunState.Pausing],
        AgentRunState.Paused =>
            [AgentRunState.Starting, AgentRunState.Running, AgentRunState.Pausing, AgentRunState.Paused],
        AgentRunState.Finalizing => [AgentRunState.Starting, AgentRunState.Running, AgentRunState.Finalizing],
        AgentRunState.Terminating => [AgentRunState.Starting, AgentRunState.Running, AgentRunState.Terminating],
        AgentRunState.Checkpointing =>
            [AgentRunState.Starting, AgentRunState.Running, AgentRunState.Terminating, AgentRunState.Checkpointing],
        AgentRunState.Finished =>
            [AgentRunState.Starting, AgentRunState.Running, AgentRunState.Terminating, AgentRunState.Finished],
        _ => [],
    };

    private static AgentCommand CreateCommand(
        AgentCommandType type,
        long expectedRunVersion,
        long commandId = 1,
        string idempotencyKey = "key-1",
        DateTimeOffset? expiresAt = null) => new()
        {
            CommandId = commandId,
            RunId = 1,
            Sequence = 1,
            Type = type,
            ActorId = "owner-1",
            IdempotencyKey = idempotencyKey,
            ExpectedRunVersion = expectedRunVersion,
            CreatedAt = Now,
            ExpiresAt = expiresAt ?? Now.AddMinutes(5),
            Message = type == AgentCommandType.Steer ? "Prefer PostgreSQL." : null,
        };

    [Fact]
    public void NewRun_HasNoRecordedCommands()
    {
        Assert.Empty(decisions.All);
    }

    [Fact]
    public void Steer_IsApplied_WithoutChangingStateOrOutcome_ButAdvancesVersion()
    {
        var run = CreateRun();
        var versionBefore = run.Version;

        var result = decisions.Apply(run, CreateCommand(AgentCommandType.Steer, versionBefore), Now);

        Assert.Equal(new CommandApplyResult.Applied(AgentRunState.Running), result);
        Assert.Equal(AgentRunState.Running, run.State);
        Assert.Null(run.Outcome);
        Assert.Equal(versionBefore + 1, run.Version);
    }

    [Theory]
    [InlineData(AgentRunState.Running, AgentCommandType.Pause, AgentRunState.Pausing)]
    [InlineData(AgentRunState.Paused, AgentCommandType.Resume, AgentRunState.Running)]
    [InlineData(AgentRunState.Running, AgentCommandType.Finalize, AgentRunState.Finalizing)]
    [InlineData(AgentRunState.Running, AgentCommandType.Cancel, AgentRunState.Finalizing)]
    [InlineData(AgentRunState.Paused, AgentCommandType.Cancel, AgentRunState.Finalizing)]
    [InlineData(AgentRunState.Running, AgentCommandType.Kill, AgentRunState.Terminating)]
    [InlineData(AgentRunState.Finalizing, AgentCommandType.Kill, AgentRunState.Terminating)]
    public void LifecycleCommand_MovesTheRunToItsTargetState(
        AgentRunState from,
        AgentCommandType type,
        AgentRunState expected)
    {
        var run = CreateRun(from);
        var versionBefore = run.Version;

        var result = decisions.Apply(run, CreateCommand(type, versionBefore), Now);

        Assert.Equal(new CommandApplyResult.Applied(expected), result);
        Assert.Equal(expected, run.State);
        Assert.Equal(versionBefore + 1, run.Version);
    }

    [Theory]
    [InlineData(AgentCommandType.Kill, AgentRunOutcome.Killed)]
    [InlineData(AgentCommandType.Cancel, AgentRunOutcome.Cancelled)]
    public void TerminalCommand_SetsTheImpliedOutcome(AgentCommandType type, AgentRunOutcome expected)
    {
        var run = CreateRun();
        var versionBefore = run.Version;

        decisions.Apply(run, CreateCommand(type, versionBefore), Now);

        Assert.Equal(expected, run.Outcome);
    }

    [Fact]
    public void Cancel_ThenFinishReport_CannotReplaceTheOperatorsOutcome()
    {
        var run = CreateRun();
        var versionBeforeCancel = run.Version;

        Assert.Equal(
            new CommandApplyResult.Applied(AgentRunState.Finalizing),
            decisions.Apply(run, CreateCommand(AgentCommandType.Cancel, versionBeforeCancel), Now));
        var versionAfterCancel = run.Version;

        Assert.False(run.TryComplete(AgentRunOutcome.Completed, Now.AddMinutes(1)));

        // The report must leave the operator's decision intact: Cancel is final, even though the run has not yet
        // reached Finished. SPEC §9.1, §11.2, §16.5.
        Assert.Equal(AgentRunState.Finalizing, run.State);
        Assert.Equal(AgentRunOutcome.Cancelled, run.Outcome);
        Assert.Equal(versionAfterCancel, run.Version);
    }

    [Fact]
    public void Finalize_LeavesTheOutcomeToTheTerminalStep()
    {
        // Finalize only asks the agent to finish; whether it did is the platform's observation. Stamping
        // Completed here would make a finalization whose grace expired read as a success. SPEC §11.2.
        var run = CreateRun();
        var versionBefore = run.Version;

        var result = decisions.Apply(run, CreateCommand(AgentCommandType.Finalize, versionBefore), Now);

        Assert.Equal(new CommandApplyResult.Applied(AgentRunState.Finalizing), result);
        Assert.Null(run.Outcome);
    }

    [Theory]
    [InlineData(AgentRunState.Running, AgentCommandType.Checkpoint)]
    [InlineData(AgentRunState.Running, AgentCommandType.RequestStatus)]
    [InlineData(AgentRunState.Paused, AgentCommandType.Steer)]
    public void NonTerminalCommand_DoesNotInventAnOutcome(AgentRunState from, AgentCommandType type)
    {
        var run = CreateRun(from);
        var versionBefore = run.Version;

        var result = decisions.Apply(run, CreateCommand(type, versionBefore), Now);

        Assert.Equal(new CommandApplyResult.Applied(from), result);
        Assert.Equal(from, run.State);
        Assert.Null(run.Outcome);
        Assert.Equal(versionBefore + 1, run.Version);
    }

    [Fact]
    public void ExpiredCommand_IsRejected_AndChangesNothing()
    {
        var run = CreateRun();
        var versionBefore = run.Version;
        var expired = CreateCommand(AgentCommandType.Steer, versionBefore, expiresAt: Now.AddSeconds(-1));

        var result = decisions.Apply(run, expired, Now);

        Assert.Equal(new CommandApplyResult.Rejected(CommandRejectionReason.Expired), result);
        Assert.Equal(AgentRunState.Running, run.State);
        Assert.Equal(versionBefore, run.Version);
        Assert.Null(run.Outcome);
    }

    [Fact]
    public void UnacceptableCommand_IsRejected_AndChangesNothing()
    {
        var run = CreateRun(AgentRunState.Finished);
        var versionBefore = run.Version;

        var result = decisions.Apply(run, CreateCommand(AgentCommandType.Kill, versionBefore), Now);

        Assert.Equal(
            new CommandApplyResult.Rejected(CommandRejectionReason.NotAcceptableInCurrentState),
            result);
        Assert.Equal(AgentRunState.Finished, run.State);
        Assert.Null(run.Outcome);
    }

    [Fact]
    public void ExtendBudget_IsRejectedAsNotImplemented_EvenWhereTheStateWouldAllowIt()
    {
        var run = CreateRun();
        var versionBefore = run.Version;
        Assert.True(CreateCommand(AgentCommandType.ExtendBudget, versionBefore).IsAcceptableIn(run.State));

        var result = decisions.Apply(run, CreateCommand(AgentCommandType.ExtendBudget, versionBefore), Now);

        Assert.Equal(new CommandApplyResult.Rejected(CommandRejectionReason.NotImplemented), result);
        Assert.Equal(AgentRunState.Running, run.State);
        Assert.Equal(versionBefore, run.Version);
    }

    [Fact]
    public void StaleExpectedVersion_IsAConflict_RaisedBeforeExpiryAndAcceptance()
    {
        var run = CreateRun();
        // Both later checks would refuse this command; the version mismatch must win so the
        // caller never mistakes a stale conflict for a verdict on the instruction itself.
        var stale = CreateCommand(AgentCommandType.Kill, run.Version + 7, expiresAt: Now.AddSeconds(-1));
        var versionBefore = run.Version;

        var result = decisions.Apply(run, stale, Now);

        Assert.Equal(new CommandApplyResult.Conflict(CommandConflictReason.VersionMismatch), result);
        Assert.Equal(AgentRunState.Running, run.State);
        Assert.Equal(versionBefore, run.Version);
    }

    [Fact]
    public void AcceptableCommandWithNoLegalEdge_IsAnIllegalTransitionConflict()
    {
        // Kill is acceptable while Checkpointing, but the closed table has no edge from
        // Checkpointing to Terminating, so acceptance passes and only the table can refuse it.
        var run = CreateRun(AgentRunState.Checkpointing);
        var versionBefore = run.Version;
        Assert.True(CreateCommand(AgentCommandType.Kill, versionBefore).IsAcceptableIn(run.State));

        var result = decisions.Apply(run, CreateCommand(AgentCommandType.Kill, versionBefore), Now);

        Assert.Equal(new CommandApplyResult.Conflict(CommandConflictReason.IllegalTransition), result);
        Assert.Equal(AgentRunState.Checkpointing, run.State);
        Assert.Equal(versionBefore, run.Version);
        Assert.Null(run.Outcome);
    }

    [Fact]
    public void DuplicateDelivery_ReplaysTheOriginalResult_WithoutDoubleAdvancing()
    {
        var run = CreateRun();
        var command = CreateCommand(AgentCommandType.Finalize, run.Version);

        var first = decisions.Apply(run, command, Now);
        var versionAfterFirst = run.Version;
        var stateAfterFirst = run.State;

        // A redelivery arrives later, after the run has already moved on.
        var second = decisions.Apply(run, command, Now.AddMinutes(1));

        Assert.Equal(first, second);
        Assert.Equal(versionAfterFirst, run.Version);
        Assert.Equal(stateAfterFirst, run.State);
        Assert.Equal(AgentRunState.Finalizing, run.State);
    }

    [Fact]
    public void DuplicateDelivery_ReplaysARejection_WithoutChangingAnything()
    {
        var run = CreateRun();
        var versionBefore = run.Version;
        var expired = CreateCommand(AgentCommandType.Steer, versionBefore, expiresAt: Now.AddSeconds(-1));

        var first = decisions.Apply(run, expired, Now);
        var second = decisions.Apply(run, expired, Now);

        Assert.Equal(new CommandApplyResult.Rejected(CommandRejectionReason.Expired), first);
        Assert.Equal(first, second);
        Assert.Equal(versionBefore, run.Version);
    }

    [Fact]
    public void DuplicateDelivery_UnderANewCommandIdWithTheSameIdempotencyKey_Replays()
    {
        var run = CreateRun();
        var versionBefore = run.Version;
        var original = CreateCommand(AgentCommandType.Steer, versionBefore, commandId: 1, idempotencyKey: "key-1");
        var retry = CreateCommand(AgentCommandType.Steer, versionBefore, commandId: 2, idempotencyKey: "key-1");

        var first = decisions.Apply(run, original, Now);
        var second = decisions.Apply(run, retry, Now);

        Assert.Equal(first, second);
        Assert.Equal(versionBefore + 1, run.Version);
    }

    [Fact]
    public void DuplicateDelivery_IgnoresServerAssignedSequenceAndTimestamps()
    {
        var run = CreateRun();
        var versionBefore = run.Version;
        var original = CreateCommand(AgentCommandType.Steer, versionBefore);
        var redelivered = new AgentCommand
        {
            CommandId = original.CommandId,
            RunId = original.RunId,
            Sequence = 99,
            Type = original.Type,
            ActorId = original.ActorId,
            IdempotencyKey = original.IdempotencyKey,
            ExpectedRunVersion = original.ExpectedRunVersion,
            CreatedAt = Now.AddMinutes(3),
            ExpiresAt = Now.AddMinutes(4),
            Message = original.Message,
        };

        var first = decisions.Apply(run, original, Now);
        var second = decisions.Apply(run, redelivered, Now.AddMinutes(3));

        Assert.Equal(first, second);
        Assert.Equal(versionBefore + 1, run.Version);
    }

    [Fact]
    public void ReusedIdempotencyKeyForADifferentInstruction_IsAConflict_NotAReplay()
    {
        var run = CreateRun();
        var versionBefore = run.Version;
        var original = CreateCommand(AgentCommandType.Steer, versionBefore, commandId: 1, idempotencyKey: "key-1");
        var different = CreateCommand(AgentCommandType.Kill, versionBefore + 1, commandId: 2, idempotencyKey: "key-1");

        decisions.Apply(run, original, Now);
        var versionAfterFirst = run.Version;
        var result = decisions.Apply(run, different, Now);

        Assert.Equal(new CommandApplyResult.Conflict(CommandConflictReason.IdempotencyKeyReuse), result);
        Assert.Equal(AgentRunState.Running, run.State);
        Assert.Equal(versionAfterFirst, run.Version);
    }

    [Fact]
    public void ReusedIdempotencyKeyForADifferentBudgetExtension_IsAConflict_NotAReplay()
    {
        // The budget limits are part of the instruction. Reusing a key with different limits must not
        // replay the earlier Applied and report success for limits the Gateway never accepted. SPEC §16.4.
        var versionBefore = 2;
        var original = CreateBudgetCommand(versionBefore, requestLimit: 20);
        var different = CreateBudgetCommand(versionBefore, requestLimit: 90);

        Assert.False(AgentCommandApplier.IsSameIntent(original, different));
        Assert.True(AgentCommandApplier.IsSameIntent(original, CreateBudgetCommand(versionBefore, requestLimit: 20)));
    }

    private static AgentCommand CreateBudgetCommand(long expectedVersion, int requestLimit) => new()
    {
        CommandId = requestLimit,
        RunId = 1,
        Sequence = 1,
        Type = AgentCommandType.ExtendBudget,
        ActorId = "owner-1",
        IdempotencyKey = "key-1",
        ExpectedRunVersion = expectedVersion,
        CreatedAt = Now,
        ExpiresAt = Now.AddMinutes(5),
        BudgetExtension = new BudgetExtension(5_000, 3_000, requestLimit, 3),
    };

    [Fact]
    public void SameCommandIdWithADifferentIdempotencyKey_IsAConflict_NotAReplay()
    {
        var run = CreateRun();
        var versionBefore = run.Version;
        var original = CreateCommand(AgentCommandType.Steer, versionBefore, commandId: 1, idempotencyKey: "key-1");
        var different = CreateCommand(AgentCommandType.Steer, versionBefore + 1, commandId: 1, idempotencyKey: "key-2");

        decisions.Apply(run, original, Now);
        var versionAfterFirst = run.Version;
        var result = decisions.Apply(run, different, Now);

        Assert.Equal(new CommandApplyResult.Conflict(CommandConflictReason.IdempotencyKeyReuse), result);
        Assert.Equal(versionAfterFirst, run.Version);
    }

    [Fact]
    public void RetryingAfterAConflict_IsAllowedOnceTheCallerReReadsTheRun()
    {
        var run = CreateRun();
        var stale = CreateCommand(AgentCommandType.Pause, run.Version + 1);

        var conflicted = decisions.Apply(run, stale, Now);
        var retried = decisions.Apply(run, CreateCommand(AgentCommandType.Pause, run.Version), Now);

        Assert.Equal(new CommandApplyResult.Conflict(CommandConflictReason.VersionMismatch), conflicted);
        Assert.Equal(new CommandApplyResult.Applied(AgentRunState.Pausing), retried);
        Assert.Equal(AgentRunState.Pausing, run.State);
        Assert.Single(decisions.All);
    }

    [Fact]
    public void RecordedDecisions_ExcludeConflicts_AndKeepRejections()
    {
        var run = CreateRun();

        decisions.Apply(
            run,
            CreateCommand(AgentCommandType.Steer, 4, commandId: 722, idempotencyKey: "key-stale"),
            Now);
        decisions.Apply(
            run,
            CreateCommand(
                AgentCommandType.Steer,
                run.Version,
                commandId: 678,
                idempotencyKey: "key-expired",
                expiresAt: Now.AddSeconds(-1)),
            Now);
        decisions.Apply(
            run,
            CreateCommand(AgentCommandType.Steer, run.Version, commandId: 721, idempotencyKey: "key-ok"),
            Now);

        Assert.Equal(
            [678, 721],
            decisions.All.Select(d => d.Command.CommandId));
    }

    [Fact]
    public void CommandForADifferentRun_Throws_InsteadOfCorruptingThisRun()
    {
        var run = CreateRun();
        var foreign = new AgentCommand
        {
            CommandId = 373,
            RunId = 2,
            Sequence = 1,
            Type = AgentCommandType.Steer,
            ActorId = "owner-1",
            IdempotencyKey = "key-x",
            ExpectedRunVersion = run.Version,
            CreatedAt = Now,
            ExpiresAt = Now.AddMinutes(5),
        };

        var versionBefore = run.Version;

        Assert.Throws<ArgumentException>(() => decisions.Apply(run, foreign, Now));
        Assert.Equal(versionBefore, run.Version);
        Assert.Empty(decisions.All);
    }
}
