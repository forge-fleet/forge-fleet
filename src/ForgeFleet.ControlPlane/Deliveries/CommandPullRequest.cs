namespace ForgeFleet.ControlPlane.Deliveries;

/// <summary>
/// One worker's request for the next batch of commands on a run it leases. The cursor is the last
/// sequence the worker finished with, so a command it never acknowledged is offered again rather
/// than skipped. SPEC §16.4.
/// </summary>
/// <param name="RunId">The run the caller leases; a pull names the run as well as the lease.</param>
/// <param name="WorkerId">The authenticated caller; must own the lease. SPEC §11.3.</param>
/// <param name="LeaseId">The lease the work belongs to.</param>
/// <param name="LeaseEpoch">The fencing epoch the caller holds. A lower epoch is refused.</param>
/// <param name="AfterSequence">
/// The highest sequence the worker has finished with. A command at or below it is never repeated.
/// </param>
/// <param name="Max">The most commands to return in one batch, already clamped by the endpoint.</param>
public sealed record CommandPullRequest(
    string RunId,
    string WorkerId,
    string LeaseId,
    long LeaseEpoch,
    long AfterSequence,
    int Max);
