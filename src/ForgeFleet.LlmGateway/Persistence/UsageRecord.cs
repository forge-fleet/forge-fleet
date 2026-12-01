using ForgeFleet.Contracts.Llm;

namespace ForgeFleet.LlmGateway.Persistence;

/// <summary>
/// One metered request as a database row. Usage is metering evidence, not request state tied to the
/// process that produced it: an operator reads it back on whichever instance answers the query, so
/// it lives beside the grants rather than in a queue on one instance. SPEC LLM-05, §15.2.
/// </summary>
public sealed class UsageRecord
{
    /// <summary>Server-generated; the caller correlates through <see cref="RequestId"/> instead.</summary>
    public long Id { get; set; }

    public required string AttemptId { get; set; }

    /// <summary>The id the caller saw in the response header, so a charge can be tied to a request.</summary>
    public required string RequestId { get; set; }

    public required string Model { get; set; }

    public required ModelRequestStatus Status { get; set; }

    public required long InputTokens { get; set; }

    public required long OutputTokens { get; set; }

    /// <summary>True when the provider reported no usage and the reservation was held. SPEC LLM-03.</summary>
    public required bool UsageEstimated { get; set; }

    public required long LatencyMilliseconds { get; set; }

    public required DateTimeOffset RecordedAt { get; set; }

    public static UsageRecord FromDomain(ModelRequestRecord record) => new()
    {
        AttemptId = record.AttemptId,
        RequestId = record.RequestId,
        Model = record.Model,
        Status = record.Status,
        InputTokens = record.InputTokens,
        OutputTokens = record.OutputTokens,
        UsageEstimated = record.UsageEstimated,
        LatencyMilliseconds = (long)record.Latency.TotalMilliseconds,
        RecordedAt = record.RecordedAt,
    };

    public ModelRequestRecord ToDomain() => new()
    {
        AttemptId = AttemptId,
        RequestId = RequestId,
        Model = Model,
        Status = Status,
        InputTokens = InputTokens,
        OutputTokens = OutputTokens,
        UsageEstimated = UsageEstimated,
        Latency = TimeSpan.FromMilliseconds(LatencyMilliseconds),
        RecordedAt = RecordedAt,
    };
}
