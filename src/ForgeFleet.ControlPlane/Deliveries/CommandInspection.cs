using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.ControlPlane.Deliveries;

/// <summary>
/// A command and its delivery status for <c>GET /v1/agent-runs/{id}/commands/{commandId}</c>. The
/// delivery is null until a worker has first been offered the command, which is how
/// <c>Accepted</c> (persisted) stays distinct from <c>Delivered</c> (handed over). SPEC §12.3.
/// </summary>
public sealed record CommandInspection(AgentCommand Command, CommandDelivery? Delivery);
