using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.Contracts.Tests;

/// <summary>
/// The pure rules that make a run terminate: the deadline, the finalization grace, the terminal edge,
/// and the cleanup progression. These are the decisions the Control Plane's reconciler performs, so
/// they are tested without a database (SPEC §11.2, §16.5, LC-13).
/// </summary>
public sealed class RunReconcilerTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    private static AgentRun Run(AgentRunState state, DateTimeOffset deadline)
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
            Deadline = deadline,
            CreatedAt = Now,
        };

        if (state is AgentRunState.Pending)
        {
            return run;
        }

        run.TryTransition(AgentRunState.Starting, Now);

        if (state is AgentRunState.Starting)
        {
            return run;
        }

        run.TryTransition(AgentRunState.Running, Now);

        switch (state)
        {
            case AgentRunState.Running:
                return run;
            case AgentRunState.Finalizing:
                run.TryTransition(AgentRunState.Finalizing, Now);
                return run;
            case AgentRunState.Terminating:
                run.TryTransition(AgentRunState.Terminating, Now);
                run.TryTerminate(RunTerminationReason.Deadline, Now, TimeSpan.Zero);
                return run;
            case AgentRunState.Finished:
                run.TryTransition(AgentRunState.Terminating, Now);
                run.TryTerminate(RunTerminationReason.Deadline, Now, TimeSpan.Zero);
                run.TryCompleteTermination(Now);
                return run;
            default:
                throw new ArgumentOutOfRangeException(nameof(state), state, "Unsupported seed state.");
        }
    }

    [Fact]
    public void LiveRun_WithinItsDeadline_IsLeftAlone()
    {
        var run = Run(AgentRunState.Running, Now.AddMinutes(10));

        Assert.Equal(RunReconciliationAction.None, RunReconciler.Decide(run, Now));
    }

    [Theory]
    [InlineData(AgentRunState.Pending)]
    [InlineData(AgentRunState.Starting)]
    [InlineData(AgentRunState.Running)]
    [InlineData(AgentRunState.Finalizing)]
    public void RunPastItsDeadline_IsTerminated(AgentRunState state)
    {
        // A run whose life is spent is stopped whatever it was doing; Pending included, because a run
        // that expired before any claim must end rather than wait for a worker that would refuse it.
        var run = Run(state, Now.AddSeconds(-1));

        Assert.Equal(RunReconciliationAction.Terminate, RunReconciler.Decide(run, Now));
    }

    [Fact]
    public void PausedRun_StopsConsumingItsDeadline_IsTerminated()
    {
        // A paused run still consumes its wall-clock deadline (SPEC §16.5), so it is terminated too.
        var run = Run(AgentRunState.Running, Now.AddSeconds(-1));
        run.TryTransition(AgentRunState.Pausing, Now);
        run.TryTransition(AgentRunState.Paused, Now);

        Assert.Equal(RunReconciliationAction.Terminate, RunReconciler.Decide(run, Now));
    }

    [Fact]
    public void FinalizingRun_BeforeItsGrace_IsLeftAlone()
    {
        var run = Run(AgentRunState.Finalizing, Now.AddMinutes(10));
        run.BoundFinalizationGrace(Now, TimeSpan.FromMinutes(2));

        Assert.Equal(RunReconciliationAction.None, RunReconciler.Decide(run, Now.AddSeconds(30)));
    }

    [Fact]
    public void FinalizingRun_PastItsGrace_IsForcedToTerminate()
    {
        var run = Run(AgentRunState.Finalizing, Now.AddMinutes(10));
        run.BoundFinalizationGrace(Now, TimeSpan.FromMinutes(2));

        Assert.Equal(
            RunReconciliationAction.ForceTermination,
            RunReconciler.Decide(run, Now.AddMinutes(2)));
    }

    [Fact]
    public void FinalizingRun_WithoutABound_IsTreatedAsExpired_NotUnbounded()
    {
        // A row written before the bound existed has no grace; leaving it would let it sit forever.
        var run = Run(AgentRunState.Finalizing, Now.AddMinutes(10));

        Assert.Equal(RunReconciliationAction.ForceTermination, RunReconciler.Decide(run, Now));
    }

    [Fact]
    public void TerminatingRun_WithoutAGrace_IsFinishedImmediately()
    {
        var run = Run(AgentRunState.Running, Now.AddMinutes(10));
        Assert.True(run.TryTerminate(RunTerminationReason.Deadline, Now, TimeSpan.Zero));

        Assert.Equal(RunReconciliationAction.Finish, RunReconciler.Decide(run, Now));
    }

    [Fact]
    public void KillWhileFinalizing_FinishesImmediately_DespiteAFutureGrace()
    {
        // Kill outranks graceful finalization: it must not wait out the grace the Finalize established.
        var run = Run(AgentRunState.Finalizing, Now.AddMinutes(10));
        run.BoundFinalizationGrace(Now, TimeSpan.FromMinutes(30));
        Assert.True(run.TryTransition(AgentRunState.Terminating, Now));
        run.SetOutcome(AgentRunOutcome.Killed);

        Assert.Equal(RunReconciliationAction.Finish, RunReconciler.Decide(run, Now));
    }

    [Fact]
    public void AnUnprovisionedFinishedRun_IsCleanedByTheControlPlane()
    {
        // A run whose lease ended before any namespace existed has nothing to delete, so the Control Plane
        // records the success itself. SPEC §11.2, ADR-0028.
        var run = Run(AgentRunState.Finished, Now.AddMinutes(10));

        Assert.Equal(RunReconciliationAction.Cleanup, RunReconciler.Decide(run, Now));
    }

    [Fact]
    public void AProvisionedFinishedRun_IsTheWorkersToClean_NotTheControlPlanes()
    {
        // Once a namespace was created for the run, its deletion belongs to the Worker, which holds the cluster
        // authority. The Control Plane must not stamp success on resources it cannot see. SPEC §16.8, LC-13.
        var run = Run(AgentRunState.Finished, Now.AddMinutes(10));
        var provisioned = AgentRun.Restore(new AgentRunSnapshot
        {
            RunId = run.RunId,
            ProjectId = run.ProjectId,
            TaskId = run.TaskId,
            RequirementsRevision = run.RequirementsRevision,
            RepositoryUrl = run.RepositoryUrl,
            Branch = run.Branch,
            Instruction = run.Instruction,
            AgentId = run.AgentId,
            AttemptId = run.AttemptId,
            WorkspaceId = "ws-attempt-1",
            State = run.State,
            Outcome = run.Outcome,
            CleanupStatus = run.CleanupStatus,
            Version = run.Version,
            LeaseEpoch = run.LeaseEpoch,
            Deadline = run.Deadline,
            CreatedAt = run.CreatedAt,
        });

        Assert.Equal(RunReconciliationAction.None, RunReconciler.Decide(provisioned, Now));
    }

    [Fact]
    public void FinishedRun_WithCleanupSucceeded_IsANoOp()
    {
        var run = Run(AgentRunState.Finished, Now.AddMinutes(10));
        Assert.True(run.TryAdvanceCleanup(CleanupStatus.InProgress, Now));
        Assert.True(run.TryAdvanceCleanup(CleanupStatus.Succeeded, Now));

        Assert.Equal(RunReconciliationAction.None, RunReconciler.Decide(run, Now));
    }

    [Fact]
    public void AProvisionedRun_KeepsItsOutcome_WhileItsCleanupRetries()
    {
        // The Worker reports Failed, then retries; the run keeps its outcome and the Control Plane leaves the
        // reclaim to it (LC-13). The separation of Outcome and CleanupStatus is what makes that representable.
        var run = Run(AgentRunState.Finished, Now.AddMinutes(10));
        run.SetOutcome(AgentRunOutcome.Lost);
        Assert.True(run.TryAdvanceCleanup(CleanupStatus.InProgress, Now));
        Assert.True(run.TryAdvanceCleanup(CleanupStatus.Failed, Now));

        Assert.Equal(AgentRunOutcome.Lost, run.Outcome);
        Assert.Equal(CleanupStatus.Failed, run.CleanupStatus);
    }

    [Fact]
    public void DeadlineTermination_FinishesAsLost_AndDoesNotWait()
    {
        var run = Run(AgentRunState.Running, Now.AddSeconds(-1));

        Assert.True(run.TryTerminate(RunTerminationReason.Deadline, Now, TimeSpan.Zero));
        Assert.Equal(AgentRunState.Terminating, run.State);
        Assert.Equal(RunTerminationReason.Deadline, run.TerminationReason);

        Assert.True(run.TryCompleteTermination(Now));
        Assert.Equal(AgentRunState.Finished, run.State);
        Assert.Equal(AgentRunOutcome.Lost, run.Outcome);
        Assert.Equal(Now, run.FinishedAt);
    }

    [Fact]
    public void ExpiredFinalizationGrace_FinishesAsFailed()
    {
        var run = Run(AgentRunState.Finalizing, Now.AddMinutes(10));
        run.BoundFinalizationGrace(Now, TimeSpan.FromMinutes(2));

        Assert.True(run.TryTerminate(
            RunTerminationReason.FinalizationGraceExpired,
            Now.AddMinutes(2),
            TimeSpan.Zero));
        Assert.True(run.TryCompleteTermination(Now.AddMinutes(2)));

        Assert.Equal(AgentRunOutcome.Failed, run.Outcome);
    }

    [Fact]
    public void AProvisionalCompleted_IsReplacedByTheReasonsOutcome()
    {
        // Finalize no longer stamps Completed, but a row written by the previous code carries it. The
        // terminal step must treat it as provisional: an expired grace means the finalization did not
        // complete, so the run is Failed, not Completed.
        var run = Run(AgentRunState.Finalizing, Now.AddMinutes(10));
        run.BoundFinalizationGrace(Now, TimeSpan.FromMinutes(1));
        run.SetOutcome(AgentRunOutcome.Completed);

        Assert.True(run.TryTerminate(
            RunTerminationReason.FinalizationGraceExpired,
            Now.AddMinutes(1),
            TimeSpan.Zero));
        Assert.True(run.TryCompleteTermination(Now.AddMinutes(1)));

        Assert.Equal(AgentRunOutcome.Failed, run.Outcome);
    }

    [Fact]
    public void OperatorOutcome_IsNeverOverwrittenByTheSweep()
    {
        var run = Run(AgentRunState.Running, Now.AddMinutes(10));
        run.SetOutcome(AgentRunOutcome.Killed);

        Assert.True(run.TryTerminate(RunTerminationReason.Deadline, Now, TimeSpan.Zero));
        Assert.True(run.TryCompleteTermination(Now));

        Assert.Equal(AgentRunOutcome.Killed, run.Outcome);
    }

    [Fact]
    public void PendingRunPastItsDeadline_TakesTheStartupFailurePath()
    {
        // The closed table has no Pending -> Terminating edge, so a never-started run is stopped via
        // Starting, which SPEC §11.2 labels "startup failure".
        var run = Run(AgentRunState.Pending, Now.AddSeconds(-1));

        Assert.True(run.TryTerminate(RunTerminationReason.Deadline, Now, TimeSpan.Zero));
        Assert.Equal(AgentRunState.Terminating, run.State);
    }

    [Fact]
    public void BoundIsRecordedOnce_SoALaterPassCannotExtendIt()
    {
        var run = Run(AgentRunState.Finalizing, Now.AddMinutes(10));

        run.BoundFinalizationGrace(Now, TimeSpan.FromMinutes(2));
        run.BoundFinalizationGrace(Now.AddMinutes(1), TimeSpan.FromMinutes(30));

        Assert.Equal(Now.AddMinutes(2), run.GraceExpiresAt);
    }

    [Fact]
    public void DeadlineTermination_TightensAFutureFinalizationGrace()
    {
        // A run finalizing with a two-minute grace whose deadline passes has no time left: the deadline's
        // zero grace replaces the later bound, so the same sweep finishes it rather than waiting.
        var run = Run(AgentRunState.Finalizing, Now.AddSeconds(-1));
        run.BoundFinalizationGrace(Now.AddMinutes(-10), TimeSpan.FromMinutes(30));

        Assert.True(run.TryTerminate(RunTerminationReason.Deadline, Now, TimeSpan.Zero));
        Assert.Equal(Now, run.GraceExpiresAt);
        Assert.Equal(RunReconciliationAction.Finish, RunReconciler.Decide(run, Now));
    }

    [Fact]
    public void NonPositiveGracePeriod_IsRejected()
    {
        var run = Run(AgentRunState.Finalizing, Now.AddMinutes(10));

        Assert.Throws<ArgumentOutOfRangeException>(
            () => run.BoundFinalizationGrace(Now, TimeSpan.Zero));
    }

    [Theory]
    [InlineData(CleanupStatus.Pending, CleanupStatus.InProgress, true)]
    [InlineData(CleanupStatus.InProgress, CleanupStatus.Succeeded, true)]
    [InlineData(CleanupStatus.InProgress, CleanupStatus.Failed, true)]
    [InlineData(CleanupStatus.Failed, CleanupStatus.InProgress, true)]
    [InlineData(CleanupStatus.Succeeded, CleanupStatus.InProgress, false)]
    [InlineData(CleanupStatus.Pending, CleanupStatus.Succeeded, false)]
    public void CleanupTransitions_AreATable(CleanupStatus from, CleanupStatus to, bool allowed)
    {
        Assert.Equal(allowed, CleanupTransitions.CanTransition(from, to));
    }
}
