using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.ControlPlane.Deliveries;

/// <summary>
/// A delivered command and the delivery row it was handed over on. The row, not the command, is what
/// makes a redelivery the same fact rather than a second one. SPEC §16.4.
/// </summary>
public sealed record PulledCommand(
    AgentCommand Command,
    CommandDelivery Delivery,
    MintedCredential? FinalizationCredential = null);
