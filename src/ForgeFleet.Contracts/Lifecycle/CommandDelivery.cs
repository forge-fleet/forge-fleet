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

    /// <summary>
    /// Rebuilds a delivery from persisted state. A store is the only caller; every other caller
    /// lets <see cref="TryAdvance"/> move it, so the transition table stays the only place an
    /// allowed move is decided. SPEC §10, §16.4.
    /// </summary>
    public static CommandDelivery Restore(CommandDeliverySnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        return new CommandDelivery
        {
            CommandId = snapshot.CommandId,
            RunId = snapshot.RunId,
            LeaseEpoch = snapshot.LeaseEpoch,
            Status = snapshot.Status,
            Attempt = snapshot.Attempt,
            DeliveredAt = snapshot.DeliveredAt,
            AcknowledgedAt = snapshot.AcknowledgedAt,
            Result = snapshot.Result,
            ErrorCode = snapshot.ErrorCode,
        };
    }

    private static readonly Dictionary<CommandDeliveryStatus, CommandDeliveryStatus[]> Allowed = new()
    {
        [CommandDeliveryStatus.Accepted] = [CommandDeliveryStatus.Delivered, CommandDeliveryStatus.Expired, CommandDeliveryStatus.Failed, CommandDeliveryStatus.Superseded],
        // Delivered -> Delivered is a redelivery: a worker that lost the response asks again and the
        // same row is handed over as a retry, which is what at-least-once means. SPEC §16.4.
        // Delivered -> Applied is the adapter's confirmation reported straight after the hand-over: an adapter that
        // applied the instruction did receive it, so requiring a separate Acknowledged report would be a step the
        // protocol does not need. Acknowledged stays reserved for "received, not yet handed over" — the no-adapter
        // case. SPEC §12.3, §16.3.
        [CommandDeliveryStatus.Delivered] =
        [
            CommandDeliveryStatus.Delivered,
            CommandDeliveryStatus.Acknowledged,
            CommandDeliveryStatus.Applied,
            CommandDeliveryStatus.Expired,
            CommandDeliveryStatus.Failed,
        ],
        [CommandDeliveryStatus.Acknowledged] = [CommandDeliveryStatus.Applied, CommandDeliveryStatus.Failed],
        [CommandDeliveryStatus.Rejected] = [],
        [CommandDeliveryStatus.Applied] = [],
        [CommandDeliveryStatus.Expired] = [],
        [CommandDeliveryStatus.Failed] = [CommandDeliveryStatus.Delivered],
        // A superseded command is terminal in both directions: it was never handed over, and the
        // higher-precedence command that overtook it has already ordered the run not to continue.
        [CommandDeliveryStatus.Superseded] = [],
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
                // Every hand-over counts, including a redelivery of a row that was already
                // Delivered: this is the retry counter SPEC §16.4 asks for, not an idempotency claim.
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
