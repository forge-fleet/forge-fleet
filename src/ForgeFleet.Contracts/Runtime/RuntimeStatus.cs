namespace ForgeFleet.Contracts.Runtime;

using ForgeFleet.Contracts.Lifecycle;

/// <summary>
/// The state a runtime adapter reports for a session, with optional detail. <see cref="SessionKnown"/> separates an
/// adapter that has no record of the id from one whose session really finished; without it a late status request and a
/// typo would look the same. SPEC §16.11.
/// </summary>
public sealed record RuntimeStatus(AgentRunState State, string? Detail = null, bool SessionKnown = true);
