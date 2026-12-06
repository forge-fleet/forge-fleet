using System.Diagnostics.CodeAnalysis;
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
    /// <summary>
    /// True only for <see cref="CommandAcknowledgementOutcome.Recorded"/>, where
    /// <see cref="RecordedDelivery"/> is set. A caller matches this instead of asserting non-null on the
    /// optional payload.
    /// </summary>
    public bool TryGetRecorded([NotNullWhen(true)] out CommandDeliveryResult? recorded)
    {
        recorded = RecordedDelivery;
        return Outcome == CommandAcknowledgementOutcome.Recorded && recorded is not null;
    }

    /// <summary>True only for <see cref="CommandAcknowledgementOutcome.Refused"/>, with the fence set.</summary>
    public bool TryGetFence(out LeaseFence fence)
    {
        if (Outcome == CommandAcknowledgementOutcome.Refused && Fence is { } refused)
        {
            fence = refused;
            return true;
        }

        fence = default;
        return false;
    }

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
