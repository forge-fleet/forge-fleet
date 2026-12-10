namespace ForgeFleet.ControlPlane.AgentRuns;

/// <summary>
/// Why a create was refused. Each value is an explicit refusal so a client is never left believing a
/// second run exists when the attempt already had one, or that a revision it named exists when it does
/// not. Maps to an <see cref="AgentRunErrorCode"/> on the wire. SPEC §12.3, §16.3.
/// </summary>
public enum CreateRunConflictReason
{
    /// <summary>
    /// The attempt already has a run created under a different idempotency key, or with different
    /// task or agent details. A run is one attempt's execution, so this is a conflict rather than a
    /// replay: answering with the stored run would report success for a create that never happened.
    /// SPEC §10, §16.3, §16.4.
    /// </summary>
    AttemptAlreadyHasRun,

    /// <summary>
    /// The same create arrived again, but the run it would return is already past its deadline.
    /// Replaying it would hand back a run that is out of time and invite the caller to use it, so it
    /// is refused with the remedy named: start a new attempt. SPEC §3, §12.3.
    /// </summary>
    ReplayOfExpiredRun,

    /// <summary>
    /// The task has advanced past the requested requirements revision. Executing the old revision would
    /// silently do stale work, so the caller must create a run for the current revision. SPEC §11.1, §11.4.
    /// </summary>
    RequirementsRevisionSuperseded,

    /// <summary>
    /// The task has no such requirements revision — the caller named a future or otherwise unknown number.
    /// This is not supersession: the task never had that revision, so the answer is <c>404</c> rather than
    /// telling the caller a newer revision superseded it. SPEC §11.1, §12.3.
    /// </summary>
    RequirementsRevisionNotFound,

    /// <summary>
    /// The task revision already has a run. A revision is executed at most once, so a second attempt for
    /// the same revision is refused rather than replacing or duplicating the accepted run. SPEC §11.1.
    /// </summary>
    TaskRevisionAlreadyHasRun,

    /// <summary>
    /// The task is no longer in a state that accepts a new run. A task in <c>Proposed</c> or <c>Ready</c>
    /// can be bound; one already running, reviewing, or terminal cannot. SPEC §11.1.
    /// </summary>
    TaskNotReady,
}
