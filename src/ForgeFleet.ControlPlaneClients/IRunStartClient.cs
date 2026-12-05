namespace ForgeFleet.ControlPlaneClients;

/// <summary>
/// Reports that the runtime started, so the Control Plane may move <c>Starting → Running</c>. The report is
/// what lets a later reconciler end the run instead of leaving it stuck in <c>Starting</c>: a run that
/// started work has left the only state from which an expired lease may requeue it. SPEC §11.2, §11.3.
/// </summary>
public interface IRunStartClient
{
    Task<RunStartOutcome> ReportRunningAsync(WorkerLease lease, CancellationToken cancellationToken);
}
