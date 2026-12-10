namespace ForgeFleet.Contracts.Events;

/// <summary>
/// One entry in a run's durable event history (SPEC §10): what happened, in the order the platform
/// recorded it. <see cref="Sequence"/> is per run and assigned by the writer, so ordering is a
/// property of the write rather than of a timestamp two writers can tie.
/// </summary>
/// <remarks>
/// <see cref="Payload"/> is a redacted JSON document. It never carries an access token, a secret, or a
/// raw prompt or response body: the event history is read by operators and QA, and those values must
/// not be readable from it (SPEC §16.11, LLM-05).
/// <para>
/// <see cref="Source"/> is not decoration. Only an <see cref="AgentEventSource.Observed"/> event is
/// the platform's own record of a fact; a <see cref="AgentEventSource.SelfReported"/> one is what the
/// agent said, and consumers must not treat it as proof of state (SPEC §11.4).
/// </para>
/// </remarks>
public sealed record AgentEvent
{
    public required long EventId { get; init; }
    public required long RunId { get; init; }

    /// <summary>
    /// Position in this run's stream, unique within the run and dense from 1 at the write. Retention may
    /// later delete a prefix and leave a gap; a survivor keeps this value. SPEC §10, ADR-0042.
    /// </summary>
    public required long Sequence { get; init; }

    /// <summary>One of <see cref="AgentEventNames"/>; the vocabulary lives in exactly that type.</summary>
    public required string Type { get; init; }

    public required AgentEventSource Source { get; init; }
    public required DateTimeOffset OccurredAt { get; init; }

    /// <summary>Redacted JSON, or <see langword="null"/> when the event carries no detail.</summary>
    public string? Payload { get; init; }

    /// <summary>
    /// Whether this is the platform's own observation rather than an agent's claim. Only
    /// <see langword="true"/> may be used to decide state; the other is evidence that the claim was
    /// made (SPEC §11.4, §16.11).
    /// </summary>
    public bool IsAuthoritative => Source is AgentEventSource.Observed;
}
