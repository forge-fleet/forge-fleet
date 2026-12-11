using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.ControlPlane.Leases;

/// <summary>
/// The persistence boundary for the runtime's finish report. A run whose adapter has ended is what lets the
/// platform leave <c>Running</c> through <c>Finalizing</c> to <c>Finished</c> with an outcome, instead of waiting
/// for its deadline. One atomic call, fenced by the lease, so a superseded holder cannot end a run it no longer
/// owns. SPEC §11.2, §11.3, §11.4.
/// </summary>
public interface IRunFinishStore
{
    /// <summary>
    /// Moves a running run <c>Running → Finalizing → Finished</c> with <paramref name="outcome"/>, appends
    /// <c>RunFinished</c> in the same transaction, and returns the recorded state. A repeat for a run this
    /// report already finished is accepted and changes nothing, so an unconfirmed report is safe to retry.
    /// A run in a state the platform already decided is refused. SPEC §11.2, §11.4, ADR-0023.
    /// </summary>
    Task<RunFinishResult> ReportFinishedAsync(
        string workerId,
        long runId,
        long leaseId,
        long leaseEpoch,
        AgentRunOutcome outcome,
        DateTimeOffset now,
        CancellationToken cancellationToken);
}
