namespace ForgeFleet.ControlPlane.Persistence;

/// <summary>
/// A transactional outbox row. The command and its event are written in one transaction so a
/// crash cannot persist a command without its event, or the reverse. SPEC §16.4 step 1.
/// </summary>
/// <remarks>
/// Nothing consumes this table yet: the Worker Controller that would does not exist. It is
/// written anyway because retrofitting an outbox after commands are already persisted means the
/// gap can never be backfilled for commands accepted while it was missing.
/// </remarks>
public sealed class OutboxMessage
{
    public long Id { get; set; }

    public string RunId { get; set; } = null!;

    /// <summary>Event name from <see cref="ForgeFleet.Contracts.Events.AgentEventNames"/>.</summary>
    public string EventType { get; set; } = null!;

    public string PayloadJson { get; set; } = null!;
    public DateTimeOffset OccurredAt { get; set; }

    /// <summary>Null until a consumer dispatches it; the dispatcher will set it once only.</summary>
    public DateTimeOffset? DispatchedAt { get; set; }
}
