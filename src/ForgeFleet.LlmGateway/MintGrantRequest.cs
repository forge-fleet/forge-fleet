namespace ForgeFleet.LlmGateway;

/// <summary>
/// Operator request to mint an attempt token. Every field is a ceiling the operator may
/// lower; the Gateway clamps to server policy, so this body can never widen access.
/// SPEC LLM-01.
/// </summary>
public sealed record MintGrantRequest
{
    public string? AttemptId { get; init; }

    public string[]? AllowedModels { get; init; }

    public int? TtlMinutes { get; init; }

    public int? RequestLimit { get; init; }

    public int? MaxConcurrentRequests { get; init; }

    public long? InputTokenLimit { get; init; }

    public long? OutputTokenLimit { get; init; }
}
