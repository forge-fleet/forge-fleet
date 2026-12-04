using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.ControlPlane.Persistence;

/// <summary>
/// The persisted <c>CommandDelivery</c> row from SPEC §10: one per command per claiming epoch. It is
/// written when a command first becomes deliverable to a worker, not at submit time, so
/// <c>Accepted</c> (persisted) and <c>Delivered</c> (handed over) stay distinct. SPEC §12.3, §16.4.
/// </summary>
/// <remarks>
/// The unique index on <c>(CommandId, LeaseEpoch)</c> is what makes a redelivery after a lost
/// acknowledgement answer the same row instead of inserting a second one: the pull finds the row for
/// the epoch that is already there rather than minting a duplicate. ADR-0022.
/// </remarks>
public sealed class CommandDeliveryRecord
{
    public string CommandId { get; set; } = null!;
    public string RunId { get; set; } = null!;
    public long LeaseEpoch { get; set; }

    public CommandDeliveryStatus Status { get; set; }
    public int Attempt { get; set; }
    public DateTimeOffset? DeliveredAt { get; set; }
    public DateTimeOffset? AcknowledgedAt { get; set; }
    public string? Result { get; set; }
    public string? ErrorCode { get; set; }

    public CommandDelivery ToDomain() => CommandDelivery.Restore(new CommandDeliverySnapshot
    {
        CommandId = CommandId,
        RunId = RunId,
        LeaseEpoch = LeaseEpoch,
        Status = Status,
        Attempt = Attempt,
        DeliveredAt = DeliveredAt,
        AcknowledgedAt = AcknowledgedAt,
        Result = Result,
        ErrorCode = ErrorCode,
    });

    /// <summary>
    /// Projects a delivery back onto this row. The delivery type is the authority on which
    /// transitions are allowed; the row only carries the result. SPEC §16.4.
    /// </summary>
    public void Apply(CommandDelivery delivery)
    {
        Status = delivery.Status;
        Attempt = delivery.Attempt;
        DeliveredAt = delivery.DeliveredAt;
        AcknowledgedAt = delivery.AcknowledgedAt;
        Result = delivery.Result;
        ErrorCode = delivery.ErrorCode;
    }

    public static CommandDeliveryRecord FromDomain(CommandDelivery delivery) => new()
    {
        CommandId = delivery.CommandId,
        RunId = delivery.RunId,
        LeaseEpoch = delivery.LeaseEpoch,
        Status = delivery.Status,
        Attempt = delivery.Attempt,
        DeliveredAt = delivery.DeliveredAt,
        AcknowledgedAt = delivery.AcknowledgedAt,
        Result = delivery.Result,
        ErrorCode = delivery.ErrorCode,
    };
}
