namespace ForgeFleet.LlmGateway;

/// <summary>
/// One server-sent event read from the provider, forwarded to the client with its payload intact.
/// The line endings are normalised to LF as the events are read, so the framing a client sees is
/// valid SSE rather than a copy of the provider's bytes. The usage is the provider's trailing
/// report, when it sends one; absence is meaningful and must never be read as zero.
/// SPEC LLM-02, LLM-03.
/// </summary>
public sealed record ProviderStreamEvent
{
    /// <summary>The event's SSE text, ready to forward. SPEC LLM-04.</summary>
    public required ReadOnlyMemory<byte> Data { get; init; }

    /// <summary>
    /// The provider's trailing usage report, when this event carries one. Absence is meaningful:
    /// the reservation is held rather than assumed free. SPEC LLM-02, LLM-03.
    /// </summary>
    public ChatCompletionUsage? Usage { get; init; }

    /// <summary>
    /// True for the provider's own end marker (<c>data: [DONE]</c>). It is the answer's end, not
    /// merely the last frame seen: the Gateway stops reading here, so a connection that lingers or
    /// resets afterwards cannot turn a completed answer into a charged failure. SPEC LLM-04.
    /// </summary>
    public bool IsCompletion { get; init; }

    /// <summary>
    /// True when the body ended before this event's terminating blank line. An EOF-terminated body
    /// is the one way a dropped connection and a clean end look alike, so the frame carries the fact
    /// rather than leaving the caller to guess, and the stream is treated as broken. SPEC LLM-04.
    /// </summary>
    public bool IsTruncated { get; init; }
}
