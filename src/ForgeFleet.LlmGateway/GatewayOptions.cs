namespace ForgeFleet.LlmGateway;

/// <summary>
/// Server policy for minting attempt-scoped grants. Every value is a ceiling: a caller may
/// ask for less, never for more. SPEC LLM-01, §15.2.
/// </summary>
public sealed class GatewayOptions
{
    public const string SectionName = "LlmGateway";

    /// <summary>
    /// Credential a trusted caller presents to mint or revoke grants. Unset disables minting
    /// entirely, so an not configured Gateway fails closed instead of issuing tokens to anyone.
    /// This is local PoC authentication; a production issuer is deferred (ADR-0003, ADR-0008).
    /// </summary>
    public string? OperatorToken { get; set; }

    /// <summary>Models the Gateway will ever forward. A grant cannot allow anything outside this set.</summary>
    public string[] AllowedModels { get; set; } = [];

    public int AttemptTtlMinutes { get; set; } = 90;

    public int RequestsPerAttempt { get; set; } = 300;

    public int MaxConcurrentRequestsPerAttempt { get; set; } = 1;

    /// <summary>Default ceiling for an attempt's input budget when the caller does not set one.</summary>
    public long InputTokenLimitPerAttempt { get; set; } = 500_000;

    public long OutputTokenLimitPerAttempt { get; set; } = 100_000;

    /// <summary>Input held for finalization, unreachable by ordinary requests. SPEC §15.2.</summary>
    public long FinalizationReserveInput { get; set; } = 20_000;

    public long FinalizationReserveOutput { get; set; } = 10_000;
}
