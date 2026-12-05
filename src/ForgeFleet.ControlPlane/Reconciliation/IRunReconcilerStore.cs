namespace ForgeFleet.ControlPlane.Reconciliation;

/// <summary>
/// The persistence boundary for the deadline reconciler. One call does one run's whole next step —
/// read, decide, lock, change, and append its event — because composing a read and a write here would
/// let two instances both act on the row they read (ADR-0011). SPEC §11.2, §16.5, ADR-0023.
/// </summary>
public interface IRunReconcilerStore
{
    /// <summary>
    /// Advances at most <paramref name="maxRuns"/> runs that a pass must consider, and reports how many
    /// it changed. Runs that nothing is due for are skipped without a write. Every mutation is a single
    /// row-locked transaction per run, so a slow dependency elsewhere cannot hold a run lock across a
    /// network call. SPEC §11.2, §16.5.
    /// </summary>
    /// <returns>The number of runs the pass changed.</returns>
    Task<int> ReconcileAsync(DateTimeOffset now, int maxRuns, CancellationToken cancellationToken);
}
