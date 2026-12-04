namespace ForgeFleet.Contracts.Events;

/// <summary>
/// Who produced an event, which decides what it is evidence of. An agent's claim that it finished is
/// evidence of the claim, not of the outcome; Kubernetes and Gateway state is independently observed
/// and may be trusted as the platform's own record. A consumer that cannot tell the two apart is one
/// forged status away from acting on a lie. SPEC §11.4, §16.11.
/// </summary>
public enum AgentEventSource
{
    /// <summary>The platform observed the fact itself: a persisted transition, a lease grant, a delivery.</summary>
    Observed,

    /// <summary>The agent reported it. Recorded, never authoritative. SPEC §11.4, §16.11.</summary>
    SelfReported,
}
