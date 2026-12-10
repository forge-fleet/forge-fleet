namespace ForgeFleet.ControlPlane.Events;

/// <summary>
/// Deletes event history that has outlived the retention window. Kept as an interface so the sweep's
/// clock and bounds are testable without a database, while production deletes in one bounded PostgreSQL
/// statement. SPEC §19, ADR-0042.
/// </summary>
public interface IEventRetentionStore
{
    /// <summary>
    /// Deletes at most <paramref name="maxEvents"/> events belonging to finished runs whose
    /// <c>FinishedAt</c> is earlier than <paramref name="finishedBefore"/>, skipping
    /// <paramref name="exemptEventTypes"/>. The run's pruned high-water mark is advanced in the same
    /// statement, so a later append never reuses a deleted sequence. Two instances may call this at
    /// once: rows are locked with <c>FOR UPDATE SKIP LOCKED</c>, so each deletes a disjoint set and a
    /// retry is idempotent. ADR-0023, ADR-0042.
    /// </summary>
    /// <returns>The number of runs whose pruned high-water mark the pass advanced.</returns>
    Task<int> PruneExpiredAsync(
        DateTimeOffset finishedBefore,
        IReadOnlyCollection<string> exemptEventTypes,
        int maxEvents,
        CancellationToken cancellationToken);
}
