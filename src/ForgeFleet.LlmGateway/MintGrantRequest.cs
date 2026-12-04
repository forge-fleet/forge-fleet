using ForgeFleet.Contracts.Llm;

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

    /// <summary>
    /// Which credential to issue. Ordinary is the default and is the token an agent holds; a
    /// finalization mint is issued only by the trusted operator on the run's transition to
    /// finalizing, and is the only credential that can spend the finalization reserve. Both share
    /// one ledger, so neither can exceed the attempt's overall hard limit. SPEC §15.2, ADR-0018.
    /// </summary>
    public GrantScope? Scope { get; init; }
}
