namespace ForgeFleet.ControlPlane.Leases;

/// <summary>
/// The persistence boundary for the runtime's start report. A run the Supervisor started is what lets the
/// platform move <c>Starting → Running</c>, and it is the only state from which a later expiry may not requeue
/// the run. One atomic call, fenced by the lease, so a superseded holder cannot report a start it did not make.
/// SPEC §11.2, §11.3.
/// </summary>
public interface IRunStartStore
{
    /// <summary>
    /// Moves the leased run <c>Starting → Running</c>, exactly once, under the lease and epoch that hold it.
    /// A repeat for a run already past <c>Starting</c> is accepted and changes nothing, so a retried report is
    /// idempotent. SPEC §11.2, §11.3.
    /// </summary>
    Task<RunStartResult> ReportRunningAsync(
        string workerId,
        string runId,
        string leaseId,
        long leaseEpoch,
        DateTimeOffset now,
        CancellationToken cancellationToken);
}
