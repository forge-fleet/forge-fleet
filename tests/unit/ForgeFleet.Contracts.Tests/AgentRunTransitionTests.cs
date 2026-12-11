using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.Contracts.Tests;

public sealed class AgentRunTransitionTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    private static AgentRun CreateRun() => new()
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

    [Fact]
    public void NewRun_StartsPending()
    {
        var run = CreateRun();

        Assert.Equal(AgentRunState.Pending, run.State);
        Assert.Equal(0, run.Version);
        Assert.Null(run.Outcome);
        Assert.Equal(CleanupStatus.Pending, run.CleanupStatus);
    }

    [Theory]
    [InlineData(AgentRunState.Pending, AgentRunState.Starting)]
    [InlineData(AgentRunState.Starting, AgentRunState.Pending)]
    [InlineData(AgentRunState.Starting, AgentRunState.Running)]
    [InlineData(AgentRunState.Starting, AgentRunState.Terminating)]
    [InlineData(AgentRunState.Running, AgentRunState.Pausing)]
    [InlineData(AgentRunState.Running, AgentRunState.Finalizing)]
    [InlineData(AgentRunState.Running, AgentRunState.Terminating)]
    [InlineData(AgentRunState.Pausing, AgentRunState.Paused)]
    [InlineData(AgentRunState.Pausing, AgentRunState.Terminating)]
    [InlineData(AgentRunState.Paused, AgentRunState.Running)]
    [InlineData(AgentRunState.Paused, AgentRunState.Finalizing)]
    [InlineData(AgentRunState.Finalizing, AgentRunState.Terminating)]
    [InlineData(AgentRunState.Finalizing, AgentRunState.Finished)]
    [InlineData(AgentRunState.Terminating, AgentRunState.Checkpointing)]
    [InlineData(AgentRunState.Terminating, AgentRunState.Finished)]
    [InlineData(AgentRunState.Checkpointing, AgentRunState.Finished)]
    public void PermittedEdges_AreAccepted(AgentRunState from, AgentRunState to)
    {
        Assert.True(AgentRunTransitions.CanTransition(from, to));
    }

    [Theory]
    [InlineData(AgentRunState.Finished, AgentRunState.Running)]
    [InlineData(AgentRunState.Finished, AgentRunState.Terminating)]
    [InlineData(AgentRunState.Running, AgentRunState.Pending)]
    [InlineData(AgentRunState.Finalizing, AgentRunState.Running)]
    [InlineData(AgentRunState.Checkpointing, AgentRunState.Running)]
    [InlineData(AgentRunState.Pending, AgentRunState.Running)]
    [InlineData(AgentRunState.Running, AgentRunState.Starting)]
    [InlineData(AgentRunState.Paused, AgentRunState.Pending)]
    public void ForbiddenEdges_AreRejected(AgentRunState from, AgentRunState to)
    {
        Assert.False(AgentRunTransitions.CanTransition(from, to));
    }

    [Fact]
    public void TryTransition_RejectsIllegalEdge_WithoutChangingStateOrVersion()
    {
        var run = CreateRun();

        var changed = run.TryTransition(AgentRunState.Running, Now);

        Assert.False(changed);
        Assert.Equal(AgentRunState.Pending, run.State);
        Assert.Equal(0, run.Version);
    }

    [Fact]
    public void TryTransition_IncrementsVersion_SoStaleCommandsConflict()
    {
        var run = CreateRun();

        run.TryTransition(AgentRunState.Starting, Now);
        run.TryTransition(AgentRunState.Running, Now);

        Assert.Equal(2, run.Version);
        Assert.Equal(Now, run.StartedAt);
    }

    [Fact]
    public void TryComplete_MovesRunningThroughFinalizingToFinished_WithTheReportedOutcome()
    {
        var run = CreateRun();
        run.TryTransition(AgentRunState.Starting, Now);
        run.TryTransition(AgentRunState.Running, Now);
        var version = run.Version;

        Assert.True(run.TryComplete(AgentRunOutcome.Completed, Now.AddMinutes(5)));

        Assert.Equal(AgentRunState.Finished, run.State);
        Assert.Equal(AgentRunOutcome.Completed, run.Outcome);
        Assert.Equal(Now.AddMinutes(5), run.FinishedAt);
        Assert.Equal(version + 2, run.Version);
    }

    [Fact]
    public void TryComplete_FromFinalizing_FinishesWithTheReportedOutcome()
    {
        var run = CreateRunIn(AgentRunState.Finalizing);
        var version = run.Version;

        Assert.True(run.TryComplete(AgentRunOutcome.Failed, Now.AddMinutes(5)));

        Assert.Equal(AgentRunState.Finished, run.State);
        Assert.Equal(AgentRunOutcome.Failed, run.Outcome);
        Assert.Equal(version + 1, run.Version);
    }

    [Theory]
    [InlineData(AgentRunState.Pending)]
    [InlineData(AgentRunState.Starting)]
    [InlineData(AgentRunState.Terminating)]
    [InlineData(AgentRunState.Finished)]
    public void TryComplete_IsRefusedFromAStateThePlatformAlreadyDecided(AgentRunState state)
    {
        var run = CreateRunIn(state);
        var version = run.Version;

        Assert.False(run.TryComplete(AgentRunOutcome.Completed, Now.AddMinutes(5)));
        Assert.Equal(state, run.State);
        Assert.Equal(version, run.Version);
        Assert.Null(run.Outcome);
    }

    [Fact]
    public void Finished_IsTerminal_AndStampsFinishedAt()
    {
        var run = CreateRun();
        run.TryTransition(AgentRunState.Starting, Now);
        run.TryTransition(AgentRunState.Terminating, Now);
        run.TryTransition(AgentRunState.Finished, Now.AddMinutes(5));

        Assert.True(run.State.IsTerminal());
        Assert.Empty(AgentRunTransitions.AllowedFrom(run.State));
        Assert.Equal(Now.AddMinutes(5), run.FinishedAt);
    }

    [Fact]
    public void Outcome_IsStoredSeparately_FromState()
    {
        var run = CreateRun();
        run.TryTransition(AgentRunState.Starting, Now);
        run.TryTransition(AgentRunState.Terminating, Now);
        run.TryTransition(AgentRunState.Finished, Now);
        Assert.True(run.TryAdvanceCleanup(CleanupStatus.InProgress, Now));
        Assert.True(run.TryAdvanceCleanup(CleanupStatus.Failed, Now));

        run.SetOutcome(AgentRunOutcome.BudgetExceeded);

        Assert.Equal(AgentRunState.Finished, run.State);
        Assert.Equal(AgentRunOutcome.BudgetExceeded, run.Outcome);
        Assert.Equal(CleanupStatus.Failed, run.CleanupStatus);
    }

    [Theory]
    [InlineData(AgentRunState.Running, true)]
    [InlineData(AgentRunState.Paused, true)]
    [InlineData(AgentRunState.Finalizing, false)]
    [InlineData(AgentRunState.Terminating, false)]
    [InlineData(AgentRunState.Checkpointing, false)]
    [InlineData(AgentRunState.Finished, false)]
    public void SteeringIsRejected_OnceFinalizingBegins(AgentRunState state, bool expected)
    {
        Assert.Equal(expected, state.AcceptsOrdinarySteering());
    }

    [Theory]
    [InlineData(AgentRunState.Starting, true)]
    [InlineData(AgentRunState.Running, true)]
    [InlineData(AgentRunState.Paused, false)]
    [InlineData(AgentRunState.Finalizing, false)]
    [InlineData(AgentRunState.Terminating, false)]
    public void OrdinaryLlmWork_IsOnlyAllowedWhileTheRunIsActuallyWorking(AgentRunState state, bool expected)
    {
        Assert.Equal(expected, state.AcceptsOrdinaryLlmWork());
    }

    [Fact]
    public void ALeaseThatLapsesBeforeAnyWork_ReturnsTheRunToTheQueue_AndReclaimingBumpsTheEpoch()
    {
        // Starting -> Pending is the one backward edge, and it exists only for this case: nothing was
        // provisioned, so the attempt need not be spent. SPEC §11.2, §11.3, ADR-0021.
        var run = CreateRun();

        Assert.True(run.TryTransition(AgentRunState.Starting, Now));
        Assert.True(run.TryTransition(AgentRunState.Pending, Now));

        Assert.Equal(AgentRunState.Pending, run.State);

        var epoch = run.AdvanceLeaseEpoch();
        Assert.Equal(1, epoch);
        Assert.Equal(1, run.LeaseEpoch);
    }

    private static AgentRun CreateRunIn(AgentRunState state)
    {
        var run = CreateRun();
        if (state is AgentRunState.Pending)
        {
            return run;
        }

        Assert.True(run.TryTransition(AgentRunState.Starting, Now));
        if (state is AgentRunState.Starting)
        {
            return run;
        }

        Assert.True(run.TryTransition(AgentRunState.Running, Now));
        if (state is AgentRunState.Running)
        {
            return run;
        }

        if (state is AgentRunState.Finalizing)
        {
            Assert.True(run.TryTransition(AgentRunState.Finalizing, Now));
            return run;
        }

        Assert.True(run.TryTransition(AgentRunState.Terminating, Now));
        if (state is AgentRunState.Terminating)
        {
            return run;
        }

        Assert.True(run.TryTransition(AgentRunState.Finished, Now));
        return run;
    }

    [Fact]
    public void IsPastDeadline_IsInclusiveAtTheDeadline()
    {
        var run = CreateRun();

        Assert.False(run.IsPastDeadline(Now.AddMinutes(89)));
        Assert.True(run.IsPastDeadline(run.Deadline));
    }
}
