namespace ForgeFleet.Contracts.Runtime;

/// <summary>
/// Where an event came from. Agent events are self-reported and must never be used as
/// proof of platform state. SPEC §11.4, §16.11.
/// </summary>
public enum RuntimeEventSource
{
    /// <summary>Emitted by the agent. Self-reported, not authoritative. SPEC §11.4.</summary>
    Agent,
    /// <summary>Observed by the Supervisor rather than the agent. SPEC §16.11.</summary>
    Supervisor,
}
