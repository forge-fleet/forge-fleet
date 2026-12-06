using ForgeFleet.Contracts.Audit;
using ForgeFleet.ControlPlane.Persistence;

namespace ForgeFleet.ControlPlane.Audit;

/// <summary>
/// Stages an audit row in the caller's context. One writer because an audit row must join the change it
/// describes when there is a change to join, and a second writer would drift from the first. The caller
/// owns <c>SaveChanges</c> and the commit, so the row and the mutation are one fact. SPEC §10, LC-08,
/// ADR-0023.
/// </summary>
internal static class AuditLog
{
    public static AuditEventRecord Stage(ControlPlaneDbContext db, NewAuditEvent auditEvent)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(auditEvent);
        ArgumentNullException.ThrowIfNull(auditEvent.Target);

        var record = new AuditEventRecord
        {
            ProjectId = auditEvent.ProjectId,
            ActorId = auditEvent.ActorId,
            Capability = auditEvent.Capability,
            Decision = auditEvent.Decision,
            RunId = auditEvent.Target.RunId,
            AttemptId = auditEvent.Target.AttemptId,
            Reason = auditEvent.Reason,
            OccurredAt = auditEvent.OccurredAt,
        };

        db.AuditEvents.Add(record);
        return record;
    }
}
