namespace ForgeFleet.Contracts.Llm;

/// <summary>
/// One metered request as the Gateway records it. Deliberately excludes prompt and
/// response bodies: attribution needs identity, model, usage, latency, and status, not
/// content. SPEC LLM-05.
/// </summary>
public sealed record ModelRequestRecord
{
    public required string AttemptId { get; init; }

    /// <summary>Correlates this record with the request the caller can observe. SPEC LLM-05.</summary>
    public required string RequestId { get; init; }

    public required string Model { get; init; }

    public required ModelRequestStatus Status { get; init; }

    public required long InputTokens { get; init; }

    public required long OutputTokens { get; init; }

    /// <summary>True when the provider did not report usage and the reservation was held. SPEC LLM-03.</summary>
    public required bool UsageEstimated { get; init; }

    public required TimeSpan Latency { get; init; }

    public required DateTimeOffset RecordedAt { get; init; }
}
