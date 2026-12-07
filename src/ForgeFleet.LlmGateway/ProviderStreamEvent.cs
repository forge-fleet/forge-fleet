namespace ForgeFleet.LlmGateway;

/// <summary>
/// One server-sent event as the provider sent it, forwarded verbatim so a BYOK client sees the
/// provider's own framing. The usage is the provider's trailing report, when it sends one; absence
/// is meaningful and must never be read as zero. SPEC LLM-02, LLM-03.
/// </summary>
public sealed record ProviderStreamEvent
{
    /// <summary>The raw event bytes, forwarded unmodified. SPEC LLM-04.</summary>
    public required ReadOnlyMemory<byte> Data { get; init; }

    /// <summary>
    /// The provider's trailing usage report, when this event carries one. Absence is meaningful:
    /// the reservation is held rather than assumed free. SPEC LLM-02, LLM-03.
    /// </summary>
    public ChatCompletionUsage? Usage { get; init; }
}
