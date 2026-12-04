using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.ControlPlane.Deliveries;

/// <summary>
/// The body of <c>GET /v1/agent-runs/{id}/commands/{commandId}</c> from SPEC §12.3. Its
/// <see cref="DeliveryStatus"/> is the command's delivery state, reported exactly as it stands so the
/// UI can keep <c>Accepted</c> distinct from <c>Applied</c>. SPEC §12.3, §16.10.
/// </summary>
public sealed record CommandInspectionResponse(
    string CommandId,
    string RunId,
    long Sequence,
    AgentCommandType Type,
    DeliveryMode Mode,
    string ActorId,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    long ExpectedRunVersion,
    CommandDeliveryStatus DeliveryStatus,
    int DeliveryAttempt,
    DateTimeOffset? DeliveredAt,
    DateTimeOffset? AcknowledgedAt,
    string? Result,
    string? ErrorCode)
{
    /// <summary>
    /// A command that no worker has been offered yet is <c>Accepted</c>: it was persisted, and delivery
    /// has not started. Reporting a made-up delivery row would blur the distinction §12.3 draws.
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
            delivery?.Status ?? CommandDeliveryStatus.Accepted,
            delivery?.Attempt ?? 0,
            delivery?.DeliveredAt,
            delivery?.AcknowledgedAt,
            delivery?.Result,
            delivery?.ErrorCode);
    }
}
