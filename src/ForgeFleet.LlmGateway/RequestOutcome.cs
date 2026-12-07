using ForgeFleet.Contracts.Llm;

namespace ForgeFleet.LlmGateway;

/// <summary>
/// How one admitted request ended, and what the ledger should record for it. The three endings
/// that matter are distinct and only one returns budget, so they are separate cases rather than a
/// record with nullable flags: a completed answer settles, a response the provider may have billed
/// but never finished charges, and only a request that never reached the provider is released.
/// SPEC §15.2, LLM-03, LLM-04, ADR-0016.
/// </summary>
internal abstract record RequestOutcome
{
    private RequestOutcome()
    {
    }

    public required ModelRequestStatus Status { get; init; }

    /// <summary>Usage the ledger is charged with; the reserved amount wherever the provider said nothing.</summary>
    public required long InputTokens { get; init; }

    public required long OutputTokens { get; init; }

    /// <summary>True when the provider did not describe its usage and the reservation was held instead. SPEC LLM-03.</summary>
    public required bool UsageEstimated { get; init; }

    /// <summary>A completed answer the provider reported, reconciled against its reservation.</summary>
    public sealed record Settled : RequestOutcome
    {
        /// <summary>Null when the provider reported no usage; the reservation is then held as unknown.</summary>
        public required long? ActualInputTokens { get; init; }

        public required long? ActualOutputTokens { get; init; }
    }

    /// <summary>
    /// A request the provider was handed but whose answer never completed. Its reservation is the
    /// only evidence of cost, so it is spent as actual usage rather than returned, and it is not
    /// recorded as unknown because the worst case is known. SPEC LLM-03, LLM-04, ADR-0016.
    /// </summary>
    public sealed record Charged : RequestOutcome;

    /// <summary>
    /// Settles a completed answer against reported usage. A missing or partial report is held at
    /// the reserved amount and flagged, so spend the provider did not describe is never treated as
    /// free. SPEC LLM-03.
    /// </summary>
    public static Settled FromUsage(
        ScopedRequest request,
        ModelRequestStatus status,
        ChatCompletionUsage? usage) => new()
        {
            Status = status,
            InputTokens = usage?.PromptTokens ?? request.ReservedInputTokens,
            OutputTokens = usage?.CompletionTokens ?? request.ReservedOutputTokens,
            ActualInputTokens = usage?.PromptTokens,
            ActualOutputTokens = usage?.CompletionTokens,
            UsageEstimated = usage?.PromptTokens is null || usage.CompletionTokens is null,
        };

    /// <summary>
    /// Charges the reservation of a request whose answer never completed. The record stays flagged as
    /// an estimate, because the amount charged is the reserved bound — an input heuristic plus the
    /// output cap — not a measurement the provider reported. On the ledger it is actual rather than
    /// unknown, because the worst case is known; on the metered record the two are different fields.
    /// SPEC LLM-03, LLM-04, ADR-0016.
    /// </summary>
    public static Charged Charge(ScopedRequest request, ModelRequestStatus status) => new()
    {
        Status = status,
        InputTokens = request.ReservedInputTokens,
        OutputTokens = request.ReservedOutputTokens,
        UsageEstimated = true,
    };
}
