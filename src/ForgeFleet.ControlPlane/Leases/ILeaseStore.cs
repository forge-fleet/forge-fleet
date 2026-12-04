namespace ForgeFleet.ControlPlane.Leases;

/// <summary>
/// The persistence boundary for leases. Operation-shaped like <see cref="AgentRuns.IAgentRunStore"/>:
/// a claim is one call rather than select-then-insert, because a caller composing two calls cannot
/// make them atomic across processes. SPEC §11.3, ADR-0011, ADR-0021.
/// </summary>
public interface ILeaseStore
{
    /// <summary>
    /// Grants at most one claimable run to <paramref name="workerId"/>: chooses a <c>Pending</c> run
    /// with no lease in force, ends any lease that has lapsed, inserts the new lease, advances the
    /// run's fencing epoch, moves <c>Pending → Starting</c>, and writes the outbox event — all in one
    /// locked transaction. Returns <see cref="LeaseClaim.NothingAvailable"/> when there is no work,
    /// which is an ordinary answer rather than an error. SPEC §11.3, §16.4.
    /// </summary>
    Task<LeaseClaim> ClaimAsync(string workerId, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>
    /// Extends a held lease for its owning worker only. A different worker, a stale epoch, or a
    /// lapsed lease is refused rather than quietly applied, because a partitioned worker that was
    /// accepted would keep a run it no longer owns. SPEC §11.3.
    /// </summary>
    Task<LeaseHeartbeatResult> HeartbeatAsync(
        string workerId,
        string leaseId,
        long leaseEpoch,
        DateTimeOffset now,
        CancellationToken cancellationToken);

    /// <summary>
    /// Gives a lease up early, so a shutting-down worker does not leave its run waiting on the lease
    /// to lapse before another worker may claim it. Same fencing as a heartbeat: only the owner at
    /// the current epoch may release, and only that release unblocks the run.
    /// SPEC §11.3, LC-09.
    /// </summary>
    Task<LeaseReleaseResult> ReleaseAsync(
        string workerId,
        string leaseId,
        long leaseEpoch,
        DateTimeOffset now,
        CancellationToken cancellationToken);
}
