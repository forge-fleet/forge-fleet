using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.ControlPlane.Deliveries;

/// <summary>
/// One command and the delivery row it was handed over on, as a worker receives it. The command's
/// server-assigned sequence is the cursor the worker echoes back; the delivery status says how far the
/// hand-over has got. SPEC §16.4.
/// </summary>
public sealed record CommandDeliveryResponse(
    string CommandId,
    string RunId,
    long Sequence,
    AgentCommandType Type,
    DeliveryMode Mode,
    string? Message,
    long? GracePeriodSeconds,
    IReadOnlyList<FinalizationAction> Actions,
    DateTimeOffset ExpiresAt,
    string Status,
    int Attempt,
    DateTimeOffset? DeliveredAt,
    DateTimeOffset? AcknowledgedAt,
    string? Result,
    string? ErrorCode,
    string? FinalizationToken,
    DateTimeOffset? CredentialExpiresAt)
{
    public static CommandDeliveryResponse FromPulled(PulledCommand pulled) =>
        FromResult(new CommandDeliveryResult(pulled.Command, pulled.Delivery)) with
        {
            FinalizationToken = pulled.FinalizationCredential?.Token,
            CredentialExpiresAt = pulled.FinalizationCredential?.ExpiresAt,
        };

    public static CommandDeliveryResponse FromResult(CommandDeliveryResult result)
    {
        var command = result.Command;
        var delivery = result.Delivery;

        return new CommandDeliveryResponse(
            command.CommandId,
            command.RunId,
            command.Sequence,
            command.Type,
            command.Mode,
            command.Message,
            command.GracePeriod is { } grace ? (long)grace.TotalSeconds : null,
            command.FinalizationActions,
            command.ExpiresAt,
            delivery.Status.ToString(),
            delivery.Attempt,
            delivery.DeliveredAt,
            delivery.AcknowledgedAt,
            delivery.Result,
            delivery.ErrorCode,
            null,
            null);
    }
}
