namespace ForgeFleet.Contracts.Lifecycle;

/// <summary>
/// Per-delivery attempt bookkeeping. Retries increment <see cref="Attempt"/>; a
/// completed command is never re-delivered. SPEC §16.4 (at-least-once, never exactly-once
/// for external side effects).
/// </summary>
public sealed class CommandDelivery
{
    public required string CommandId { get; init; }
    public required string RunId { get; init; }
    public required long LeaseEpoch { get; init; }

    public CommandDeliveryStatus Status { get; private set; } = CommandDeliveryStatus.Accepted;
    public int Attempt { get; private set; }
    public DateTimeOffset? DeliveredAt { get; private set; }
    public DateTimeOffset? AcknowledgedAt { get; private set; }
    public string? Result { get; private set; }
    public string? ErrorCode { get; private set; }

    private static readonly Dictionary<CommandDeliveryStatus, CommandDeliveryStatus[]> Allowed = new()
    {
        [CommandDeliveryStatus.Accepted] = [CommandDeliveryStatus.Delivered, CommandDeliveryStatus.Expired, CommandDeliveryStatus.Failed],
        [CommandDeliveryStatus.Delivered] = [CommandDeliveryStatus.Acknowledged, CommandDeliveryStatus.Expired, CommandDeliveryStatus.Failed],
        [CommandDeliveryStatus.Acknowledged] = [CommandDeliveryStatus.Applied, CommandDeliveryStatus.Failed],
        [CommandDeliveryStatus.Rejected] = [],
        [CommandDeliveryStatus.Applied] = [],
        [CommandDeliveryStatus.Expired] = [],
        [CommandDeliveryStatus.Failed] = [CommandDeliveryStatus.Delivered],
    };

    public static bool CanAdvance(CommandDeliveryStatus from, CommandDeliveryStatus to) =>
        Allowed.TryGetValue(from, out var targets) && targets.Contains(to);

    public bool TryAdvance(CommandDeliveryStatus to, DateTimeOffset now, string? result = null, string? errorCode = null)
    {
        if (!CanAdvance(Status, to))
        {
            return false;
        }

        Status = to;
        Result = result ?? Result;
        ErrorCode = errorCode ?? ErrorCode;

        switch (to)
        {
            case CommandDeliveryStatus.Delivered:
                Attempt++;
                DeliveredAt = now;
                break;
            case CommandDeliveryStatus.Acknowledged:
                AcknowledgedAt = now;
                break;
        }

        return true;
    }
}
