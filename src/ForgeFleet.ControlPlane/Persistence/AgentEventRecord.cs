using ForgeFleet.Contracts.Events;

namespace ForgeFleet.ControlPlane.Persistence;

/// <summary>
/// The persisted <see cref="AgentEvent"/> row from SPEC §10. The unique index on
/// <c>(RunId, Sequence)</c> is what makes the per-run order a database guarantee rather than a
/// convention: two writers that compute the same next number cannot both commit. SPEC §10, §16.11.
/// </summary>
public sealed class AgentEventRecord
{
    public string EventId { get; set; } = null!;
    public string RunId { get; set; } = null!;
    public long Sequence { get; set; }

    /// <summary>One of <see cref="AgentEventNames"/>; the column is wide enough for the vocabulary.</summary>
    public string Type { get; set; } = null!;

    public AgentEventSource Source { get; set; }
    public DateTimeOffset OccurredAt { get; set; }

    /// <summary>Redacted JSON. Never a token, a secret, or a raw prompt or response body. SPEC §16.11.</summary>
    public string? PayloadJson { get; set; }

    public AgentEvent ToDomain() => new()
    {
        EventId = EventId,
        RunId = RunId,
        Sequence = Sequence,
        Type = Type,
        Source = Source,
        OccurredAt = OccurredAt,
        Payload = PayloadJson,
    };
}
