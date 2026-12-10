using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.Contracts.Tests;

public sealed class CommandPermissionProjectionTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>
    /// Every (state, command) pair, so a divergence between the projection and the submit path is a
    /// failing row rather than something reconciled by hand. §16.10.
    /// </summary>
    public static TheoryData<AgentRunState, AgentCommandType> EveryPair
    {
        get
        {
            var data = new TheoryData<AgentRunState, AgentCommandType>();
            foreach (var state in Enum.GetValues<AgentRunState>())
            {
                foreach (var type in Enum.GetValues<AgentCommandType>())
                {
                    data.Add(state, type);
                }
            }

            return data;
        }
    }

    private static AgentRun Run(AgentRunState state)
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
            Deadline = Now.AddMinutes(90),
            CreatedAt = Now,
        };

        foreach (var step in Path(state))
        {
            Assert.True(run.TryTransition(step, Now), $"The test's own path to {state} must be legal.");
        }

        return run;
    }

    /// <summary>
    /// One legal path from <see cref="AgentRunState.Pending"/> to <paramref name="state"/>. The closed
    /// table is a graph, not a line, so the path is written out rather than searched.
    /// </summary>
    private static AgentRunState[] Path(AgentRunState state) => state switch
    {
        AgentRunState.Pending => [],
        AgentRunState.Starting => [AgentRunState.Starting],
        AgentRunState.Running => [AgentRunState.Starting, AgentRunState.Running],
        AgentRunState.Pausing => [AgentRunState.Starting, AgentRunState.Running, AgentRunState.Pausing],
        AgentRunState.Paused =>
            [AgentRunState.Starting, AgentRunState.Running, AgentRunState.Pausing, AgentRunState.Paused],
        AgentRunState.Finalizing =>
            [AgentRunState.Starting, AgentRunState.Running, AgentRunState.Finalizing],
        AgentRunState.Terminating =>
            [AgentRunState.Starting, AgentRunState.Running, AgentRunState.Terminating],
        AgentRunState.Checkpointing =>
            [AgentRunState.Starting, AgentRunState.Running, AgentRunState.Terminating, AgentRunState.Checkpointing],
        AgentRunState.Finished =>
            [AgentRunState.Starting, AgentRunState.Running, AgentRunState.Terminating, AgentRunState.Finished],
        _ => throw new InvalidOperationException($"Unhandled state {state}."),
    };

    /// <summary>
    /// The submit path's own answer for the same pair, computed through the production applier with a
    /// fresh run so nothing is shared with the projection. §16.10, AC "the projection's verdict equals
    /// the submit path's outcome".
    /// </summary>
    private static bool SubmitPathAccepts(AgentRunState state, AgentCommandType type)
    {
        var run = Run(state);
        // The command is written against the run's real version, so no version conflict masks the
        // answer; only acceptance and the transition table decide.
        var command = new AgentCommand
        {
            CommandId = 1,
            RunId = 1,
            Sequence = 1,
            Type = type,
            ActorId = "operator-42",
            IdempotencyKey = "key-1",
            ExpectedRunVersion = run.Version,
            CreatedAt = Now,
            ExpiresAt = Now.AddMinutes(15),
        };

        // ExtendBudget has its own submit-path decision, because its eligibility is judged before the
        // Gateway is called (ADR-0026); the plain applier deliberately answers NotImplemented for it.
        return command.Type == AgentCommandType.ExtendBudget
            ? AgentCommandApplier.ValidateBudgetExtension(run, command, Now, new BudgetExtension(1, 1, 1, 1))
                is CommandApplyResult.Applied
            : AgentCommandApplier.Apply(run, command, prior: null, Now, TimeSpan.FromMinutes(1))
                is CommandApplyResult.Applied;
    }

    [Theory]
    [MemberData(nameof(EveryPair))]
    public void Projection_AgreesWithSubmitPath_ForEveryStateAndCommand(AgentRunState state, AgentCommandType type)
    {
        var verdict = CommandPermissionProjection.VerdictFor(
            type,
            state,
            requiredCapability: "capability-1",
            callerHasCapability: _ => true);

        var expected = SubmitPathAccepts(state, type);
        var actual = verdict is CommandVerdict.Allowed;

        Assert.True(
            expected == actual,
            $"Divergence for {type} in {state}: submit path accepted={expected}, projection={verdict}.");
    }

    [Theory]
    [MemberData(nameof(EveryPair))]
    public void Projection_ListsEveryCommandType_AndNeverOmitsOne(AgentRunState state, AgentCommandType type)
    {
        var permissions = CommandPermissionProjection.Project(state, _ => "capability-1", _ => true);

        Assert.Contains(permissions, p => p.Type == type);
        Assert.Equal(Enum.GetValues<AgentCommandType>().Length, permissions.Count);
    }

    [Fact]
    public void PausedRun_OffersSteer_ButNotOrdinaryWork()
    {
        var permissions = CommandPermissionProjection.Project(
            AgentRunState.Paused,
            _ => "steer",
            _ => true);

        // Steering is accepted while paused, so the surface still offers it. SPEC §16.5.
        Assert.IsType<CommandVerdict.Allowed>(
            permissions.Single(p => p.Type == AgentCommandType.Steer).Verdict);

        // "Not ordinary work" is the run's own predicate, not a command refusal: a paused run has
        // confirmed cessation of new LLM turns, so the Gateway stops enforcing the ordinary budget.
        // The projection reports commands; the absence of ordinary work is the state's property.
        // SPEC §16.5, and the transition table is unchanged by this read.
        Assert.False(AgentRunState.Paused.AcceptsOrdinaryLlmWork());
    }

    [Fact]
    public void FinalizingRun_RefusesSteer_AndOffersKill()
    {
        var permissions = CommandPermissionProjection.Project(
            AgentRunState.Finalizing,
            _ => "steer",
            _ => true);

        Assert.IsType<CommandVerdict.Refused>(
            permissions.Single(p => p.Type == AgentCommandType.Steer).Verdict);
        Assert.IsType<CommandVerdict.Allowed>(
            permissions.Single(p => p.Type == AgentCommandType.Kill).Verdict);
    }

    [Fact]
    public void MissingCapability_IsRefusedWithItsName()
    {
        var verdict = CommandPermissionProjection.VerdictFor(
            AgentCommandType.ExtendBudget,
            AgentRunState.Running,
            requiredCapability: "budget",
            callerHasCapability: _ => false);

        var refused = Assert.IsType<CommandVerdict.Refused>(verdict);
        var capability = Assert.IsType<CommandRefusalReason.Capability>(refused.Reason);
        Assert.Equal("budget", capability.Name);
    }

    [Fact]
    public void TypeWithNoPolicy_IsRefusedAsPolicyMissing_NotAllowedByDefault()
    {
        var verdict = CommandPermissionProjection.VerdictFor(
            AgentCommandType.Steer,
            AgentRunState.Running,
            requiredCapability: null,
            callerHasCapability: _ => true);

        var refused = Assert.IsType<CommandVerdict.Refused>(verdict);
        Assert.IsType<CommandRefusalReason.PolicyMissing>(refused.Reason);
    }

    [Fact]
    public void Capability_IsJudgedBeforeState_AsTheMiddlewareRunsBeforeTheHandler()
    {
        // The run is terminal, so the state would refuse too; the gate refuses first, so the answer names
        // the capability. This mirrors the submit path, where the middleware never enters the handler.
        var verdict = CommandPermissionProjection.VerdictFor(
            AgentCommandType.Kill,
            AgentRunState.Finished,
            requiredCapability: "kill",
            callerHasCapability: _ => false);

        var refused = Assert.IsType<CommandVerdict.Refused>(verdict);
        Assert.IsType<CommandRefusalReason.Capability>(refused.Reason);
    }

    [Theory]
    [InlineData(AgentCommandType.Kill, CommandConfirmation.RequiredExceptIncidentAutomation)]
    [InlineData(AgentCommandType.Finalize, CommandConfirmation.Required)]
    [InlineData(AgentCommandType.Cancel, CommandConfirmation.Required)]
    [InlineData(AgentCommandType.ExtendBudget, CommandConfirmation.Required)]
    [InlineData(AgentCommandType.Steer, CommandConfirmation.NotRequired)]
    [InlineData(AgentCommandType.RequestStatus, CommandConfirmation.NotRequired)]
    [InlineData(AgentCommandType.Pause, CommandConfirmation.NotRequired)]
    [InlineData(AgentCommandType.Resume, CommandConfirmation.NotRequired)]
    [InlineData(AgentCommandType.Checkpoint, CommandConfirmation.NotRequired)]
    public void Confirmation_IsData_WithTheKillIncidentExemption(
        AgentCommandType type,
        CommandConfirmation expected)
    {
        Assert.Equal(expected, CommandPermissionProjection.ConfirmationFor(type));
    }

    [Fact]
    public void Confirmation_DefaultsToRequired_ForATypeWithNoPolicy()
    {
        // The arm exists for the day a command type ships without an entry: it must be treated as
        // consequential, never silently safe. A value outside the enum models that type without
        // inventing a contract member, so flipping the default to NotRequired fails here.
        Assert.Equal(
            CommandConfirmation.Required,
            CommandPermissionProjection.ConfirmationFor((AgentCommandType)int.MaxValue));
    }

    [Fact]
    public void TransitionRefusal_IsDistinctFromAStateRefusal()
    {
        // Kill is acceptable while Checkpointing but the table has no edge to Terminating, so the submit
        // path answers IllegalTransition rather than NotAcceptableInCurrentState. SPEC §11.2.
        var verdict = CommandPermissionProjection.VerdictFor(
            AgentCommandType.Kill,
            AgentRunState.Checkpointing,
            requiredCapability: "kill",
            callerHasCapability: _ => true);

        var refused = Assert.IsType<CommandVerdict.Refused>(verdict);
        Assert.IsType<CommandRefusalReason.Transition>(refused.Reason);
    }
}
