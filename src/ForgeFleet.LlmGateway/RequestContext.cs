using System.Diagnostics;
using ForgeFleet.Contracts.Llm;

namespace ForgeFleet.LlmGateway;

/// <summary>
/// The per-request context every metered record needs at the end of its lifetime: which attempt
/// and request it belongs to, which model was asked for, and when the request started. Carrying it
/// as one value keeps <see cref="GatewayService"/>'s recording helper to one argument — the record
/// itself — so the two token counts cannot be transposed at the call site. SPEC LLM-05.
/// </summary>
internal sealed record RequestContext(
    string AttemptId,
    string RequestId,
    string Model,
    long StartedTimestamp)
{
    /// <summary>
    /// Builds the record for this request, filling in latency and the recording instant from the
    /// clock. The caller supplies only what it observed about the outcome.
    /// </summary>
    public ModelRequestRecord ToRecord(
        ModelRequestStatus status,
        long inputTokens,
        long outputTokens,
        bool usageEstimated,
        DateTimeOffset recordedAt) => new()
        {
            AttemptId = AttemptId,
            RequestId = RequestId,
            Model = Model,
            Status = status,
            InputTokens = inputTokens,
            OutputTokens = outputTokens,
            UsageEstimated = usageEstimated,
            Latency = Stopwatch.GetElapsedTime(StartedTimestamp, Stopwatch.GetTimestamp()),
            RecordedAt = recordedAt,
        };
}
