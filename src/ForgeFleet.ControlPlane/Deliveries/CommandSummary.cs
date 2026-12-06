using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.ControlPlane.Deliveries;

/// <summary>
/// One command on a run as a list reports it: identity, instruction type and mode, and the current
/// delivery status with the epoch that produced it. <see cref="LeaseEpoch"/> is null exactly when no
/// <c>command_deliveries</c> row exists yet, which is the never-pulled case — the status then comes
/// from the <c>commands</c> row, so <c>Accepted</c> (persisted) stays distinct from <c>Delivered</c>
/// (handed over). It deliberately omits the message, finalization actions, and the delivery's result
/// and error detail: a list is a summary, not a payload. SPEC §12.3, ADR-0032, ADR-0036.
/// </summary>
/// <param name="DeliveryStatus">The latest delivery's status, or the command row's status when none exists.</param>
/// <param name="LeaseEpoch">The epoch of the latest delivery row, or null when the command was never pulled.</param>
public sealed record CommandSummary(
    long CommandId,
    long RunId,
    long Sequence,
    AgentCommandType Type,
    DeliveryMode Mode,
    string ActorId,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    CommandDeliveryStatus DeliveryStatus,
    long? LeaseEpoch);
