namespace ForgeFleet.ControlPlane.AgentRuns;

/// <summary>
/// The stable codes the run endpoints put in a problem response's <c>reason</c> extension, so a
/// client branches on a value it can pin instead of on prose that may be reworded. Every rejection
/// and conflict reason appears here; the enum is the wire vocabulary, the per-case enums are the
/// internal decision. SPEC §12.3.
/// </summary>
public enum AgentRunErrorCode
{
    /// <summary>No run exists with that id. SPEC §12.3.</summary>
    RunNotFound,

    /// <summary>The attempt already has a run and this create is not a replay of it. SPEC §10, §16.4.</summary>
    AttemptAlreadyHasRun,

    /// <summary>The attempt's run is past its deadline, so it cannot be replayed or reused. SPEC §3.</summary>
    ReplayOfExpiredRun,

    /// <summary>The requested deadline is not in the future, so the run would be born expired. SPEC §3.</summary>
    DeadlineNotInFuture,
}
