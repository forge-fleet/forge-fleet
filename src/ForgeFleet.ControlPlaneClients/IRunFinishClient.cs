using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.ControlPlaneClients;

/// <summary>
/// Reports that the adapter's session for a leased run ended, so the Control Plane may move the run
/// <c>Running → Finalizing → Finished</c> with the reported outcome. The report is what lets the next round begin
/// without waiting for the run's deadline to end a run whose work is already done. SPEC §11.2, §11.3, §11.4.
/// </summary>
public interface IRunFinishClient
{
    /// <summary>
    /// Reports the adapter's terminal result. <paramref name="outcome"/> is the Supervisor's claim — it maps a
    /// process result to <see cref="AgentRunOutcome.Completed"/> or <see cref="AgentRunOutcome.Failed"/> — while
    /// the Control Plane decides whether the transition applies. SPEC §11.4.
    /// </summary>
    Task<RunFinishOutcome> ReportFinishedAsync(
        WorkerLease lease,
        AgentRunOutcome outcome,
        CancellationToken cancellationToken);
}
