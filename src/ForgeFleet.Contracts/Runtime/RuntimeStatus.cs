namespace ForgeFleet.Contracts.Runtime;

using ForgeFleet.Contracts.Lifecycle;

/// <summary>
/// The state a runtime adapter reports for a session, with optional detail. SPEC §16.11.
/// </summary>
public sealed record RuntimeStatus(AgentRunState State, string? Detail = null);
