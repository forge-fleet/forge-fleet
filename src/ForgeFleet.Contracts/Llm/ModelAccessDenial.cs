namespace ForgeFleet.Contracts.Llm;

/// <summary>
/// Why a model request was refused. The Gateway maps each value to a distinct HTTP status
/// so a caller can tell "not your model" from "out of budget" — SPEC §16.3 forbids
/// substituting a different behavior silently.
/// </summary>
public enum ModelAccessDenial
{
    /// <summary>Not a denial. Only valid on an allowed decision.</summary>
    None,

    /// <summary>No grant matches the presented token. SPEC LLM-01.</summary>
    TokenUnknown,

    /// <summary>The grant's TTL elapsed. SPEC LLM-01.</summary>
    TokenExpired,

    /// <summary>The grant was revoked, for example because the run hit its hard limit. SPEC LLM-04.</summary>
    TokenRevoked,

    /// <summary>The requested model is outside the grant's allowlist. SPEC LLM-01.</summary>
    ModelNotAllowed,

    /// <summary>The grant's request cap is spent. SPEC LLM-01.</summary>
    RequestLimitReached,

    /// <summary>The run budget cannot absorb the request. SPEC LLM-02, LLM-03.</summary>
    BudgetExhausted,

    /// <summary>Another request for the same attempt is in flight. SPEC LLM-01.</summary>
    ConcurrencyLimitReached,
}
