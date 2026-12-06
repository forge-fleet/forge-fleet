using System.Text.Json.Serialization;
using ForgeFleet.Contracts.Audit;

namespace ForgeFleet.ControlPlane.Audit;

/// <summary>
/// One audit row as <c>GET /v1/audit-events</c> returns it. It deliberately carries no task, agent, or
/// payload — a refusal can be aimed at another project's run, so the target is only its identity. A run the
/// caller may not see is still named by id, which is the one thing the decision already revealed.
/// SPEC §10, §12.3, LC-08.
/// </summary>
public sealed record AuditEventResponse(
    long AuditEventId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? ProjectId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ActorId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Capability,
    AuditDecision Decision,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? RunId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AttemptId,
    string Reason,
    DateTimeOffset OccurredAt)
{
    public static AuditEventResponse FromDomain(AuditEvent auditEvent) => new(
        auditEvent.AuditEventId,
        auditEvent.ProjectId,
        auditEvent.ActorId,
        auditEvent.Capability,
        auditEvent.Decision,
        auditEvent.Target.RunId,
        auditEvent.Target.AttemptId,
        auditEvent.Reason,
        auditEvent.OccurredAt);
}
