namespace ForgeFleet.Contracts.Lifecycle;

/// <summary>
/// The pure decision rule for a run's next reconciliation step. Kept in <c>Contracts</c> so the Control
/// Plane's background reconciler and a test reach the same answer without a database.
/// SPEC §3, §11.2, §16.5.
/// </summary>
/// <remarks>
/// The order of checks is the rule, not an implementation detail:
/// <list type="number">
/// <item>A terminal run is finished; all that remains is cleanup, and a successful cleanup is a no-op.</item>
/// <item>An expired run is stopped before anything else. A claim refuses a run past its deadline, so a
/// sweep never races a worker for a run that is about to end.</item>
/// <item>A <c>Finalizing</c> run past its grace is forced to terminate.</item>
/// <item>A <c>Terminating</c> run is finished once its grace has run out — no checkpoint can be taken
/// yet, so <c>Terminating → Finished</c> is the only edge to take.</item>
/// <item>Everything else is live and left alone.</item>
/// </list>
/// </remarks>
public static class RunReconciler
{
    /// <summary>
    /// The next step for <paramref name="run"/> at <paramref name="now"/>. Pure: it reads the run and
    /// changes nothing, so the caller decides whether the change is legal before it commits it.
    /// SPEC §11.2, §16.5, LC-13.
    /// </summary>
    /// <param name="checkpointAvailable">
    /// Whether a workspace exists that could be checkpointed. Nothing can be today, so the honest path
    /// is <c>Terminating → Finished</c>; when the Checkpoint Job lands this decides
    /// <c>Terminating → Checkpointing</c> instead (SPEC §16.6).
    /// </param>
    public static RunReconciliationAction Decide(
        AgentRun run,
        DateTimeOffset now,
        bool checkpointAvailable = false)
    {
        ArgumentNullException.ThrowIfNull(run);

        if (run.State is AgentRunState.Finished)
        {
            // Cleanup is the Worker's for a run that was ever provisioned: it holds the cluster
            // authority, the Control Plane does not (issue #33). A run that never got a workspace has
            // nothing to delete, so recording success here is honest rather than a stub — and it keeps
            // a deadline-terminated Pending run from sitting at Pending forever.
            return run.WorkspaceId is null && run.CleanupStatus is CleanupStatus.Pending
                ? RunReconciliationAction.Cleanup
                : RunReconciliationAction.None;
        }

        if (run.State is AgentRunState.Terminating)
        {
            // A checkpoint, once one exists, is a wait; today there is none, so the run may finish.
            if (checkpointAvailable)
            {
                return RunReconciliationAction.None;
            }

            // An operator's Kill records no termination reason, and it must terminate immediately even if
            // it interrupted a Finalizing run whose grace has time left — waiting would be the "Kill waits
            // on the agent" failure SPEC §9.1 forbids. Only a grace this platform ordered is waited out.
            return run.TerminationReason is null
                || run.GraceExpiresAt is not { } grace
                || now >= grace
                ? RunReconciliationAction.Finish
                : RunReconciliationAction.None;
        }

        if (run.IsPastDeadline(now))
        {
            return RunReconciliationAction.Terminate;
        }

        if (run.State is AgentRunState.Finalizing)
        {
            // A bound is recorded in the transaction that enters Finalizing. A row without one — written
            // before that bound existed — is treated as already expired rather than as an unbounded wait,
            // because no run may sit in Finalizing forever (SPEC §11.2).
            return run.GraceExpiresAt is null || now >= run.GraceExpiresAt
                ? RunReconciliationAction.ForceTermination
                : RunReconciliationAction.None;
        }

        return RunReconciliationAction.None;
    }
}
