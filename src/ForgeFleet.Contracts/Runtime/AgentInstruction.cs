namespace ForgeFleet.Contracts.Runtime;

using ForgeFleet.Contracts.Lifecycle;

/// <summary>
/// A steering instruction handed to the adapter. The mode is explicit so an unsupported
/// mode fails rather than degrading. SPEC §16.3.
/// </summary>
public sealed record AgentInstruction(string Message, DeliveryMode Mode, string ActorId);
