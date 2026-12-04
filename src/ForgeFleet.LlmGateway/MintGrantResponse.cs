using ForgeFleet.Contracts.Llm;

namespace ForgeFleet.LlmGateway;

/// <summary>
/// Response to a mint. <see cref="Token"/> is the only place the raw credential ever appears;
/// it is not recorded, not logged, and not stored — the Gateway keeps only its hash.
/// SPEC LLM-01.
/// </summary>
public sealed record MintGrantResponse
{
    public required string AttemptId { get; init; }

    public required string Token { get; init; }

    public required DateTimeOffset ExpiresAt { get; init; }

    public required IReadOnlyCollection<string> AllowedModels { get; init; }

    public required int RequestLimit { get; init; }

    public required int MaxConcurrentRequests { get; init; }

    public required long InputTokenLimit { get; init; }

    public required long OutputTokenLimit { get; init; }

    /// <summary>The credential issued, so the caller knows whether it can spend the finalization reserve.</summary>
    public required GrantScope Scope { get; init; }
}
