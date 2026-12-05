namespace ForgeFleet.Worker;

/// <summary>
/// A check the Worker runs before each mutation it makes for a leased run: it reports whether the lease is
/// still held at the epoch the mutation was computed for. The Worker's concrete check is a lease heartbeat,
/// whose answer the Control Plane decides with <c>Lease.CheckWrite</c> — the one fencing predicate both sides
/// share, not a second one written here (SPEC §11.3, ADR-0021).
/// </summary>
/// <remarks>
/// It is a delegate rather than a captured lease so the cluster adapter can call it between object groups: a
/// Worker that lost the run mid-apply stops before the next object instead of finishing work the new holder
/// will find half-applied (issue #33).
/// </remarks>
/// <returns><see langword="true"/> while the presented epoch is still the accepted one.</returns>
public delegate Task<bool> WorkspaceFence(CancellationToken cancellationToken);
