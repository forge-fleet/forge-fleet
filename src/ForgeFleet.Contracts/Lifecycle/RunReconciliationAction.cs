namespace ForgeFleet.Contracts.Lifecycle;

/// <summary>
/// What the platform must do to a run in its next reconciliation step. The reconciler reads this and
/// performs it; the decision itself is a pure function so two instances and any test agree on the
/// order of the rules (SPEC §11.2, §16.5).
/// </summary>
public enum RunReconciliationAction
{
    /// <summary>Nothing is due: the run is live and within its deadline, or terminal and cleaned up.</summary>
    None,

    /// <summary>Its deadline passed while it was still live. Move it into <see cref="AgentRunState.Terminating"/>.</summary>
    Terminate,

    /// <summary>
    /// It sat in <see cref="AgentRunState.Finalizing"/> past its bounded grace period without finishing.
    /// SPEC §11.2 (<c>Finalizing --&gt; Terminating: Done / grace expired</c>).
    /// </summary>
    ForceTermination,

    /// <summary>
    /// It is <see cref="AgentRunState.Terminating"/> with nothing left to wait for, so it may reach
    /// <see cref="AgentRunState.Finished"/> and record its outcome.
    /// </summary>
    Finish,

    /// <summary>
    /// It is <see cref="AgentRunState.Finished"/> with cleanup not yet done: reclaim and record the
    /// result. A previous failure is retried from here (LC-13).
    /// </summary>
    Cleanup,
}
