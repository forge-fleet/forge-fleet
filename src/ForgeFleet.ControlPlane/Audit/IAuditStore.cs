using ForgeFleet.Contracts.Audit;

namespace ForgeFleet.ControlPlane.Audit;

/// <summary>
/// The write side of the audit trail. One store call per decision, so an allow that mutates state joins
/// the handler's own transaction and a refusal — which has no handler to join — is its own unit of work.
/// A getter plus a setter could not be atomic across processes; this is the single composition point the
/// issue's acceptance criteria name. SPEC §9.1, §10, LC-08, ADR-0023.
/// </summary>
public interface IAuditStore
{
    /// <summary>
    /// Stages the row in the caller's context without committing it. An allow that mutates state calls
    /// this inside the same transaction as the mutation, so a failed mutation rolls the audit row back
    /// with it — the [ADR-0023](../../../../docs/adr/0023-durable-agent-event-log.md) discipline. The
    /// caller owns <c>SaveChanges</c> and the commit.
    /// </summary>
    void Stage(NewAuditEvent auditEvent);

    /// <summary>
    /// Writes the row and commits it on its own, for a refusal that has no handler transaction to join.
    /// This exists rather than <see cref="Stage"/> because a refusal writes nothing else: requiring a
    /// transaction around a request that is about to be refused would be inventing one for no change.
    /// SPEC §9.1, LC-08.
    /// </summary>
    Task<AuditEvent> RecordAsync(NewAuditEvent auditEvent, CancellationToken cancellationToken);

    /// <summary>
    /// One page of the caller's project's decisions, newest first, keyset-paged on the audit id. The
    /// cursor is an id, not an offset, so a decision recorded while a caller is paging can neither be
    /// skipped nor shift a row already returned. A project-wide decision (no <c>ProjectId</c>) is not on
    /// a project's page, because it belongs to no project. SPEC §12.3, ADR-0032, ADR-0033.
    /// </summary>
    Task<AuditEventPage> ListAsync(AuditEventListQuery query, CancellationToken cancellationToken);
}
