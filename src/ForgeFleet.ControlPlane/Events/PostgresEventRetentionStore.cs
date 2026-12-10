using System.Text.Json;
using ForgeFleet.ControlPlane.Persistence;
using Microsoft.EntityFrameworkCore;

namespace ForgeFleet.ControlPlane.Events;

/// <summary>
/// Prunes event rows in PostgreSQL. One statement selects a bounded set of candidates, locks them with
/// <c>SKIP LOCKED</c>, deletes them, and advances each affected run's pruned high-water mark, so two
/// instances can sweep concurrently without deleting the same row twice or leaving the marker behind.
/// Event ids and sequences are never rewritten; a survivor keeps its original <c>Sequence</c>.
/// SPEC §10, §16.11, ADR-0023, ADR-0042.
/// </summary>
public sealed class PostgresEventRetentionStore(ControlPlaneDbContext db) : IEventRetentionStore
{
    public async Task<int> PruneExpiredAsync(
        DateTimeOffset finishedBefore,
        IReadOnlyCollection<string> exemptEventTypes,
        int maxEvents,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(exemptEventTypes);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxEvents, 1);

        // A JSON array keeps the exception list one typed parameter and makes an empty list valid
        // (an empty PostgreSQL array parameter cannot always be inferred by the provider).
        var exemptJson = JsonSerializer.Serialize(exemptEventTypes);

        // The whole sweep is one statement: the expired CTE locks only the rows this transaction will
        // delete, so a second instance skips them instead of blocking. The deleted CTE returns the run
        // and sequence of every row actually removed, and marked advances the run's high-water mark
        // with GREATEST so a concurrent pass can never move it backwards. A run that never finishes is
        // excluded by FinishedAt, not by a caller's filter, so in-flight history is never touched.
        return await db.Database.ExecuteSqlAsync(
            $"""
            WITH expired AS (
                SELECT e."EventId"
                FROM control_plane.agent_events AS e
                INNER JOIN control_plane.agent_runs AS r ON r."RunId" = e."RunId"
                WHERE r."State" = 'Finished'
                  AND r."FinishedAt" IS NOT NULL
                  AND r."FinishedAt" < {finishedBefore}
                  AND e."Type" NOT IN (SELECT jsonb_array_elements_text({exemptJson}::jsonb))
                ORDER BY e."EventId"
                LIMIT {maxEvents}
                FOR UPDATE OF e SKIP LOCKED
            ),
            deleted AS (
                DELETE FROM control_plane.agent_events AS e
                USING expired
                WHERE e."EventId" = expired."EventId"
                RETURNING e."RunId", e."Sequence"
            ),
            marked AS (
                SELECT "RunId", max("Sequence") AS "Through"
                FROM deleted
                GROUP BY "RunId"
            )
            UPDATE control_plane.agent_runs AS r
            SET "EventHistoryPrunedThroughSequence" = GREATEST(
                COALESCE(r."EventHistoryPrunedThroughSequence", 0),
                marked."Through")
            FROM marked
            WHERE r."RunId" = marked."RunId";
            """,
            cancellationToken);
    }
}
