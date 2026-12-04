using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.ControlPlane.Deliveries;

/// <summary>
/// A delivery that was just recorded, together with the command it belongs to, so the answer describes
/// the command rather than only its status. SPEC §16.4.
/// </summary>
public sealed record CommandDeliveryResult(AgentCommand Command, CommandDelivery Delivery);
