using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.ControlPlane.Deliveries;

/// <summary>
/// The body of <c>GET /v1/agent-runs/{id}/commands/{commandId}</c> from SPEC §12.3. Its
/// <see cref="DeliveryStatus"/> is the command's delivery state, reported exactly as it stands so the
/// UI can keep <c>Accepted</c> distinct from <c>Applied</c>. SPEC §12.3, §16.10.
/// </summary>
public sealed record CommandInspectionResponse(
    long CommandId,
    long RunId,
    long Sequence,
    AgentCommandType Type,
    DeliveryMode Mode,
    string ActorId,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    long ExpectedRunVersion,
    CommandDeliveryStatus DeliveryStatus,
    long? LeaseEpoch,
    int DeliveryAttempt,
    DateTimeOffset? DeliveredAt,
    DateTimeOffset? AcknowledgedAt,
    string? Result,
    string? ErrorCode)
{
    /// <summary>
    /// A command that no worker has been offered reports the status its row was persisted with:
    /// <c>Accepted</c> for one that awaits delivery, <c>Rejected</c> or <c>Failed</c> for a submit-time
    /// decision that will never be delivered. Reporting a made-up delivery row would blur the
    /// distinction §12.3 draws, and falling back to <c>Accepted</c> would contradict the command list for
    /// a refused command. ADR-0036.
    /// </summary>
    public static CommandInspectionResponse FromInspection(CommandInspection inspection)
    {
        var command = inspection.Command;
        var delivery = inspection.Delivery;

        return new CommandInspectionResponse(
            command.CommandId,
            command.RunId,
            command.Sequence,
            command.Type,
            command.Mode,
            command.ActorId,
            command.CreatedAt,
            command.ExpiresAt,
            command.ExpectedRunVersion,
            delivery?.Status ?? inspection.PersistedStatus,
            delivery?.LeaseEpoch,
            delivery?.Attempt ?? 0,
            delivery?.DeliveredAt,
            delivery?.AcknowledgedAt,
            delivery?.Result,
            delivery?.ErrorCode);
    }
}
