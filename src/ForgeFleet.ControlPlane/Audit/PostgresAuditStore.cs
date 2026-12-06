using ForgeFleet.Contracts.Audit;
using ForgeFleet.ControlPlane.Persistence;
using Microsoft.EntityFrameworkCore;

namespace ForgeFleet.ControlPlane.Audit;

/// <summary>
/// The audit trail in PostgreSQL. Nothing is buffered in process: every write is a row and every page is a
/// query, so a second instance behind a load balancer sees the same trail (ADR-0011). SPEC §10, §12.3, LC-08.
/// </summary>
public sealed class PostgresAuditStore(ControlPlaneDbContext db) : IAuditStore
{
    public void Stage(NewAuditEvent auditEvent) => AuditLog.Stage(db, auditEvent);

    public async Task<AuditEvent> RecordAsync(NewAuditEvent auditEvent, CancellationToken cancellationToken)
    {
        var record = AuditLog.Stage(db, auditEvent);
        await db.SaveChangesAsync(cancellationToken);
        return record.ToDomain();
    }

    public async Task<AuditEventPage> ListAsync(AuditEventListQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentOutOfRangeException.ThrowIfLessThan(query.Max, 1);

        // The project predicate is in the query, so a row filed under another project is never on the page.
        // A row with no project (a caller whose token names none) is not a project's trail.
        var rows = await db.AuditEvents
            .AsNoTracking()
            .Where(e => e.ProjectId == query.ProjectId)
            .Where(e => query.AfterAuditEventId == null || e.AuditEventId < query.AfterAuditEventId)
            .OrderByDescending(e => e.AuditEventId)
            // One extra row distinguishes "the page was full" from "that was everything".
            .Take(query.Max + 1)
            .ToListAsync(cancellationToken);

        var hasMore = rows.Count > query.Max;
        if (hasMore)
        {
            rows.RemoveAt(rows.Count - 1);
        }

        var events = rows.ConvertAll(row => row.ToDomain());

        // The cursor is the last id handed back, so a resumed read neither repeats nor skips the boundary.
        // An empty page leaves the caller's cursor where it was.
        var next = events.Count > 0 ? events[^1].AuditEventId : query.AfterAuditEventId;

        return new AuditEventPage(events, next, hasMore);
    }
}
