namespace ForgeFleet.ControlPlane.Audit;

/// <summary>
/// One page request for <c>GET /v1/audit-events</c>: the caller's project and the keyset cursor.
/// <see cref="AfterAuditEventId"/> is the last audit id a previous page returned, so the next page reads
/// strictly older decisions and a row written meanwhile — which always receives a larger id — can neither
/// appear unexpectedly nor shift a row already paged over. SPEC §12.3, ADR-0032.
/// </summary>
/// <param name="ProjectId">The caller's project; the query filters on it, so another project's decisions are unreachable.</param>
/// <param name="AfterAuditEventId">The cursor: return rows with a smaller audit id than this, when supplied.</param>
/// <param name="Max">The page bound, already clamped by the endpoint.</param>
public sealed record AuditEventListQuery(
    long ProjectId,
    long? AfterAuditEventId,
    int Max);
