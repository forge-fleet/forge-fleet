namespace ForgeFleet.Contracts.Lifecycle;

/// <summary>
/// The persisted facts of one command's delivery to one claiming epoch, as a value. A store maps its
/// row to this snapshot and <see cref="CommandDelivery.Restore"/> is the only way back, so delivery
/// state is never mutated through a second, unchecked path. SPEC §10, §16.4.
/// </summary>
public sealed record CommandDeliverySnapshot
{
    public required string CommandId { get; init; }
    public required string RunId { get; init; }
    public required long LeaseEpoch { get; init; }

    public CommandDeliveryStatus Status { get; init; } = CommandDeliveryStatus.Accepted;
    public int Attempt { get; init; }
    public DateTimeOffset? DeliveredAt { get; init; }
    public DateTimeOffset? AcknowledgedAt { get; init; }
    public string? Result { get; init; }
    public string? ErrorCode { get; init; }
}
