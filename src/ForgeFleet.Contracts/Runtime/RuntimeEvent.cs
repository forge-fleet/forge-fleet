namespace ForgeFleet.Contracts.Runtime;

/// <summary>
/// An event from the agent. Agent events are self-reported and must never be used as
/// proof of platform state; Kubernetes and Gateway state is observed independently.
/// SPEC §11.4, §16.11.
/// </summary>
public sealed record RuntimeEvent(RuntimeEventSource Source, string Type, DateTimeOffset OccurredAt, string? Payload = null);
