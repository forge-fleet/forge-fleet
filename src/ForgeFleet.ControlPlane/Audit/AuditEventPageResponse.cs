namespace ForgeFleet.ControlPlane.Audit;

/// <summary>
/// The body of an audit page. <see cref="NextAuditEventId"/> is the cursor to pass as <c>after</c> next,
/// and <see cref="HasMore"/> says whether another page follows. An empty <see cref="Events"/> with
/// <see cref="HasMore"/> false is a project with nothing beyond the cursor, not an error. SPEC §12.3.
/// </summary>
public sealed record AuditEventPageResponse(
    long? NextAuditEventId,
    bool HasMore,
    IReadOnlyList<AuditEventResponse> Events);
