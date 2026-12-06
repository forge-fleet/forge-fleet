using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.ControlPlane.Deliveries;

/// <summary>
/// A command and its delivery status for <c>GET /v1/agent-runs/{id}/commands/{commandId}</c>. The
/// delivery is null until a worker has first been offered the command, which is how
/// <c>Accepted</c> (persisted) stays distinct from <c>Delivered</c> (handed over). SPEC §12.3.
/// </summary>
/// <param name="Command">The command row as it was persisted.</param>
/// <param name="Delivery">The latest delivery row, or null when the command was never pulled.</param>
/// <param name="PersistedStatus">
/// The status the command row was written with: <c>Accepted</c> normally, but <c>Rejected</c> or
/// <c>Failed</c> for a submit-time decision, which is persisted and never delivered. Reading it is what
/// keeps this answer and the command list from disagreeing about a refused command. ADR-0036.
/// </param>
public sealed record CommandInspection(
    AgentCommand Command,
    CommandDelivery? Delivery,
    CommandDeliveryStatus PersistedStatus);
