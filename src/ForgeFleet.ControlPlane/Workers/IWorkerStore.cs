using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.ControlPlane.Workers;

/// <summary>
/// Registration-shaped persistence for workers: register or refresh, heartbeat, and deregister. Two
/// methods that return the row are enough — unlike a lease, there is no second party whose competing
/// write a claim must exclude, only the worker itself.
/// </summary>
/// <remarks>
/// A read-then-write is one call, never a getter plus a setter, for the same reason
/// <c>ILeaseStore</c> is operation-shaped: two Control Plane instances must be able to serve one
/// worker without either losing the other's write. A refresh takes the worker's row lock for its
/// read, so the state it decides from cannot be changed by a concurrent writer before its own write
/// commits (ADR-0011, ADR-0025).
/// </remarks>
public interface IWorkerStore
{
    /// <summary>
    /// Records the worker, or refreshes an existing row. Idempotent by <c>workerId</c>: a restart
    /// reuses the row and keeps its original <c>RegisteredAt</c>, so a restart is not a new worker.
    /// The write is one transaction. It appends no <c>AgentEvent</c>: that log is a per-run stream and
    /// registration belongs to no run, so the gap is recorded in ADR-0023 and §27 rather than filled
    /// with an invented name (SPEC §16.3). SPEC §10, ADR-0025.
    /// <para>
    /// A refresh sets the declared state to <paramref name="registration"/>'s except that a stored
    /// <see cref="WorkerState.Unready"/> is sticky: a worker's registration never clears the platform's
    /// verdict (ADR-0025).
    /// </para>
    /// </summary>
    /// <returns>
    /// The stored row as the platform now reports it, and whether this call created it. A refresh is
    /// not a creation, so an endpoint can answer <c>201</c> once and <c>200</c> thereafter without a
    /// second read or an inference from equal timestamps.
    /// </returns>
    Task<(Worker Worker, bool Created)> RegisterAsync(
        string workerId,
        WorkerRegistration registration,
        DateTimeOffset now,
        CancellationToken cancellationToken);

    /// <summary>
    /// Moves the heartbeat to <paramref name="now"/> and returns the state the platform assigns. A
    /// heartbeat never revives a worker the platform marked unready, and never clears draining: only a
    /// fresh registration does either (ADR-0025).
    /// </summary>
    /// <returns>The stored row, or <see langword="null"/> when the worker is not registered.</returns>
    Task<Worker?> HeartbeatAsync(string workerId, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>
    /// Removes the worker's registration so it stops being offered work. Idempotent for the same
    /// reason a lease release is: a shutting-down worker cannot know whether its deregistration
    /// already landed. SPEC §16.4, ADR-0025.
    /// </summary>
    /// <remarks>
    /// The row is tombstoned, not deleted: a platform <see cref="WorkerState.Unready"/> verdict must
    /// outlive the registration, or a following registration would insert a fresh <c>Ready</c> row and
    /// lift the gate. A tombstoned worker is <see cref="WorkerReadiness.NotRegistered"/> and is revived
    /// in place by the next registration. ADR-0025.
    /// </remarks>
    Task DeregisterAsync(string workerId, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>
    /// The worker's readiness right now, in one read, so a claim can refuse a worker the platform
    /// cannot vouch for without a second round trip. SPEC §19, ADR-0025.
    /// </summary>
    Task<WorkerReadiness> ReadinessAsync(string workerId, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>
    /// Every registered worker with its readiness at <paramref name="now"/>, optionally narrowed to one
    /// verdict. A tombstoned worker is absent: it is <see cref="WorkerReadiness.NotRegistered"/>, which no
    /// list row can report. The verdict comes from <see cref="Worker.ReadinessAt"/>, the same predicate a
    /// claim refuses with, so a list and a refusal cannot disagree. SPEC §12.3, ADR-0025, ADR-0033.
    /// </summary>
    /// <param name="readiness">
    /// Only workers holding this verdict, or <see langword="null"/> for every registered worker.
    /// <see cref="WorkerReadiness.NotRegistered"/> is refused rather than answered with an empty list.
    /// </param>
    Task<IReadOnlyList<WorkerSummary>> ListAsync(
        WorkerReadiness? readiness,
        DateTimeOffset now,
        CancellationToken cancellationToken);
}
