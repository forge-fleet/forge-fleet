using ForgeFleet.Contracts.Audit;

namespace ForgeFleet.ControlPlane.Audit;

/// <summary>
/// One page of a project's audit trail, newest first. <see cref="NextAuditEventId"/> is the cursor to send
/// as <c>after</c> next, and <see cref="HasMore"/> says whether another page follows. The store returns
/// domain values, never the table row, so the endpoint depends on the projection rather than the schema.
/// SPEC §12.3, ADR-0032.
/// </summary>
/// <param name="Events">The decisions on this page, ordered by descending audit id.</param>
/// <param name="NextAuditEventId">
/// The cursor to pass as <c>after</c> next: the smallest audit id on this page, or the request's cursor
/// unchanged when the page was empty.
/// </param>
/// <param name="HasMore">Whether older decisions remain beyond this page.</param>
public sealed record AuditEventPage(
    IReadOnlyList<AuditEvent> Events,
    long? NextAuditEventId,
    bool HasMore);
