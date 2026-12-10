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
        long runId,
        long projectId,
        long afterSequence,
        int max,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(max, 1);

        // An unknown run is a 404, not an empty page: a caller must be able to tell "no such run"
        // from "this run has nothing yet". The project predicate is part of the check, so another
        // project's run is a 404 too rather than a 403 that would confirm it exists. The row also
        // carries the retention marker, so an empty page can say the history expired rather than
        // implying nothing ever happened. SPEC §12.3, ADR-0030, ADR-0042.
        var run = await db.AgentRuns
            .AsNoTracking()
            .Where(r => r.RunId == runId && r.ProjectId == projectId)
            .Select(r => new { r.EventHistoryPrunedThroughSequence })
            .SingleOrDefaultAsync(cancellationToken);

        if (run is null)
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

        return new AgentEventPage(
            events,
            nextSequence,
            hasMore,
            run.EventHistoryPrunedThroughSequence is not null);
    }
}
