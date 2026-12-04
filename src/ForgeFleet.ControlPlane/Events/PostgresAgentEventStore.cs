using ForgeFleet.ControlPlane.Persistence;
using Microsoft.EntityFrameworkCore;

namespace ForgeFleet.ControlPlane.Events;

/// <summary>
/// Reads a run's event history from PostgreSQL, newest page bounded and ordered by the per-run
/// sequence the writers assigned. Nothing is buffered between requests: every page is a query, so a
/// second instance behind a load balancer sees the same history (ADR-0011, ADR-0023). SPEC §12.3.
/// </summary>
public sealed class PostgresAgentEventStore(ControlPlaneDbContext db) : IAgentEventStore
{
    public async Task<AgentEventPage?> ReadAsync(
        string runId,
        long afterSequence,
        int max,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(max, 1);

        // An unknown run is a 404, not an empty page: a caller must be able to tell "no such run"
        // from "this run has nothing yet". SPEC §12.3.
        var exists = await db.AgentRuns
            .AsNoTracking()
            .AnyAsync(r => r.RunId == runId, cancellationToken);

        if (!exists)
        {
            return null;
        }

        // One extra row distinguishes "the page was full" from "that was everything".
        var rows = await db.AgentEvents
            .AsNoTracking()
            .Where(e => e.RunId == runId && e.Sequence > afterSequence)
            .OrderBy(e => e.Sequence)
            .Take(max + 1)
            .ToListAsync(cancellationToken);

        var hasMore = rows.Count > max;
        if (hasMore)
        {
            rows.RemoveAt(rows.Count - 1);
        }

        var events = rows.ConvertAll(row => row.ToDomain());

        // The cursor is the last sequence handed back, so a resumed read neither repeats nor skips
        // the boundary. An empty page leaves the caller's cursor where it was.
        var nextSequence = events.Count > 0 ? events[^1].Sequence : afterSequence;

        return new AgentEventPage(events, nextSequence, hasMore);
    }
}
