using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.ControlPlane.Deliveries;

/// <summary>
/// The answer to an acknowledgement. <see cref="Recorded"/> carries the delivery as it now stands;
/// a <see cref="Refused"/> names the <see cref="LeaseFence"/> so the worker can tell a lost lease from
/// a stale epoch. SPEC §11.3, §16.4.
/// </summary>
public sealed record CommandAcknowledgementResult(
    CommandAcknowledgementOutcome Outcome,
    CommandDeliveryResult? RecordedDelivery = null,
    CommandDelivery? Delivery = null,
    LeaseFence? Fence = null)
{
    public static CommandAcknowledgementResult Recorded(CommandDeliveryResult delivery) =>
        new(CommandAcknowledgementOutcome.Recorded, RecordedDelivery: delivery);

    public static CommandAcknowledgementResult CommandNotFound() =>
        new(CommandAcknowledgementOutcome.CommandNotFound);

    public static CommandAcknowledgementResult RunNotFound() =>
        new(CommandAcknowledgementOutcome.RunNotFound);

    public static CommandAcknowledgementResult Refused(LeaseFence fence) =>
        new(CommandAcknowledgementOutcome.Refused, Fence: fence);

    public static CommandAcknowledgementResult NotAllowed(CommandDelivery delivery) =>
        new(CommandAcknowledgementOutcome.NotAllowed, Delivery: delivery);

    public static CommandAcknowledgementResult NotDelivered() =>
        new(CommandAcknowledgementOutcome.NotDelivered);
}
