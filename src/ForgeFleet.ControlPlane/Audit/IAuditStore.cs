using ForgeFleet.Contracts.Audit;

namespace ForgeFleet.ControlPlane.Audit;

/// <summary>
/// The write and read side of the audit trail. A refusal — which has no handler to join — is one call to
/// <see cref="RecordAsync"/>, and an allow is staged inside the mutation's own transaction by
/// <c>IAgentRunStore.SubmitAsync</c>, so neither is a middleware write followed by a second handler write.
/// A getter plus a setter could not be atomic across processes; this is the composition point the issue's
/// acceptance criteria name. SPEC §9.1, §10, LC-08, ADR-0023, ADR-0034.
/// </summary>
public interface IAuditStore
{
    /// <summary>
    /// Writes the row and commits it on its own, for a refusal that has no handler transaction to join.
    /// This is the refusal path specifically because a refusal writes nothing else: requiring a
    /// transaction around a request that is about to be refused would be inventing one for no change. The
    /// allow path does not use it — <c>PostgresAgentRunStore</c> stages its row through the internal
    /// <c>AuditLog.Stage</c> into the mutation's own transaction. SPEC §9.1, LC-08, ADR-0034.
    /// </summary>
    Task<AuditEvent> RecordAsync(NewAuditEvent auditEvent, CancellationToken cancellationToken);

    /// <summary>
    /// One page of the caller's project's decisions, newest first, keyset-paged on the audit id. The
    /// cursor is an id, not an offset, so a decision recorded while a caller is paging can neither be
    /// skipped nor shift a row already returned. A row recorded under no project (a caller whose token
    /// names none) is on no project's page; it is recorded rather than dropped, and becomes readable only
    /// once an actor-scoped read exists. SPEC §12.3, ADR-0032, ADR-0033.
    /// </summary>
    Task<AuditEventPage> ListAsync(AuditEventListQuery query, CancellationToken cancellationToken);
}
