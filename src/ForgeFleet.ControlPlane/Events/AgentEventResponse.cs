using ForgeFleet.Contracts.Events;

namespace ForgeFleet.ControlPlane.Events;

/// <summary>
/// One event as the history endpoint returns it. <see cref="Source"/> is the string the enum names,
/// so a consumer filters on <c>Observed</c> versus <c>SelfReported</c> rather than trusting every row
/// equally (SPEC §11.4, §16.11). <see cref="Payload"/> is redacted JSON that carries no secret.
/// </summary>
public sealed record AgentEventResponse(
    string EventId,
    string RunId,
    long Sequence,
    string Type,
    AgentEventSource Source,
    DateTimeOffset OccurredAt,
    string? Payload)
{
    public static AgentEventResponse FromDomain(AgentEvent agentEvent) => new(
        agentEvent.EventId,
        agentEvent.RunId,
        agentEvent.Sequence,
        agentEvent.Type,
        agentEvent.Source,
        agentEvent.OccurredAt,
        agentEvent.Payload);
}
