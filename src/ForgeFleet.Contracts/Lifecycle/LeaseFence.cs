namespace ForgeFleet.Contracts.Lifecycle;

/// <summary>
/// Whether a write presented under a worker id and fencing epoch may act on a lease. SPEC §11.3
/// rejects a write from the wrong worker or a stale epoch; it is refused, never applied.
/// </summary>
public enum LeaseFence
{
    /// <summary>The caller owns this lease at the current epoch, and it has not lapsed.</summary>
    Accepted,

    /// <summary>Another worker holds the lease. A partitioned worker must not keep a run it lost.</summary>
    WrongWorker,

    /// <summary>
    /// The presented epoch is not the run's current one, so a later holder has superseded this
    /// caller. A late result from an older epoch is refused. SPEC §11.3.
    /// </summary>
    StaleEpoch,

    /// <summary>The lease expired or was released, so nothing it was held for is still in force.</summary>
    Lapsed,
}
