namespace ForgeFleet.Contracts.Lifecycle;

/// <summary>
/// Where a worker stands with respect to taking new work. SPEC §10 names <c>Worker</c> as a platform
/// entity; this is the closed set of states it may hold.
/// </summary>
public enum WorkerState
{
    /// <summary>Willing to take work, subject to the heartbeat timeout in <see cref="Worker.IsReadyAt"/>.</summary>
    Ready,

    /// <summary>Finishing what it already holds and refusing new work, so it can shut down.</summary>
    Draining,

    /// <summary>
    /// The platform's verdict that the worker must not be offered work — for example because a
    /// capability check failed. A worker never declares this about itself; only a reconciler records
    /// it (ADR-0025).
    /// </summary>
    Unready,
}
