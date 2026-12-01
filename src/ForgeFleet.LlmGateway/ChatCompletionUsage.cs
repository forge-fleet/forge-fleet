namespace ForgeFleet.LlmGateway;

/// <summary>
/// Usage reported by the provider, when it reports any. Absence is meaningful: it means the
/// reservation must be held conservatively rather than assumed free. SPEC LLM-02, LLM-03.
/// </summary>
public sealed record ChatCompletionUsage
{
    public int? PromptTokens { get; init; }

    public int? CompletionTokens { get; init; }
}
