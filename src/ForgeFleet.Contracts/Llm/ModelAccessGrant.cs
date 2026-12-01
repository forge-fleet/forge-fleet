namespace ForgeFleet.Contracts.Llm;

/// <summary>
/// What one opaque attempt-scoped token is allowed to do at the LLM Gateway. The token
/// itself is never stored here: this is the policy the Gateway looks up after hashing the
/// presented credential, so a leaked grant cannot be replayed as a credential.
/// SPEC LLM-01.
/// </summary>
public sealed class ModelAccessGrant
{
    public required string AttemptId { get; init; }

    /// <summary>
    /// SHA-256 of the token the agent was issued, lowercase hex. The raw token exists only
    /// in the response that minted it. SPEC LLM-01.
    /// </summary>
    public required string TokenHash { get; init; }

    public required IReadOnlySet<string> AllowedModels { get; init; }

    /// <summary>Absolute instant the grant stops being usable, regardless of revocation.</summary>
    public required DateTimeOffset ExpiresAt { get; init; }

    public required int RequestLimit { get; init; }

    public required int MaxConcurrentRequests { get; init; }

    /// <summary>
    /// Set when the grant is withdrawn before its TTL, for example because the run's hard
    /// budget limit was reached. Revocation must work regardless of agent state. SPEC LLM-04.
    /// </summary>
    public DateTimeOffset? RevokedAt { get; init; }

    public bool IsRevoked => RevokedAt is not null;

    /// <summary>
    /// A copy withdrawn at <paramref name="revokedAt"/>. Revocation replaces the record rather
    /// than editing it, so what was issued stays auditable. SPEC LLM-04.
    /// </summary>
    public ModelAccessGrant WithRevokedAt(DateTimeOffset revokedAt) => new()
    {
        AttemptId = AttemptId,
        TokenHash = TokenHash,
        AllowedModels = AllowedModels,
        ExpiresAt = ExpiresAt,
        RequestLimit = RequestLimit,
        MaxConcurrentRequests = MaxConcurrentRequests,
        RevokedAt = revokedAt,
    };

    /// <summary>
    /// Checks only the time-dependent conditions and the two counters. The model allowlist is a
    /// separate decision because a store claims counters without knowing which model was asked
    /// for; callers must evaluate the model first. SPEC LLM-01.
    /// </summary>
    public ModelAccessDecision EvaluateAnyModel(DateTimeOffset now, int requestsUsed, int inFlight)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(requestsUsed);
        ArgumentOutOfRangeException.ThrowIfNegative(inFlight);

        if (IsRevoked)
        {
            return ModelAccessDecision.Deny(ModelAccessDenial.TokenRevoked);
        }

        if (now >= ExpiresAt)
        {
            return ModelAccessDecision.Deny(ModelAccessDenial.TokenExpired);
        }

        if (requestsUsed >= RequestLimit)
        {
            return ModelAccessDecision.Deny(ModelAccessDenial.RequestLimitReached);
        }

        return inFlight >= MaxConcurrentRequests
            ? ModelAccessDecision.Deny(ModelAccessDenial.ConcurrencyLimitReached)
            : ModelAccessDecision.Allow();
    }

    /// <summary>
    /// Model allowlisting is an exact, case-sensitive match. A near-miss model name is
    /// refused rather than resolved to the closest allowed one. SPEC LLM-01, §16.3.
    /// </summary>
    public bool AllowsModel(string model) => AllowedModels.Contains(model);

    /// <summary>
    /// Decides whether this grant permits the request. Checks run strongest-first so a
    /// revoked grant reports revocation rather than an incidental limit, and a caller can
    /// never learn whether a model is allowed on a token that is no longer valid.
    /// Budget is deliberately not consulted here: it is mutable accounting state owned by
    /// <see cref="Lifecycle.RunBudget"/>. SPEC LLM-01, LLM-04.
    /// </summary>
    public ModelAccessDecision Evaluate(string model, DateTimeOffset now, int requestsUsed, int inFlight)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentOutOfRangeException.ThrowIfNegative(requestsUsed);
        ArgumentOutOfRangeException.ThrowIfNegative(inFlight);

        if (IsRevoked)
        {
            return ModelAccessDecision.Deny(ModelAccessDenial.TokenRevoked);
        }

        if (now >= ExpiresAt)
        {
            return ModelAccessDecision.Deny(ModelAccessDenial.TokenExpired);
        }

        if (!AllowsModel(model))
        {
            return ModelAccessDecision.Deny(ModelAccessDenial.ModelNotAllowed);
        }

        if (requestsUsed >= RequestLimit)
        {
            return ModelAccessDecision.Deny(ModelAccessDenial.RequestLimitReached);
        }

        if (inFlight >= MaxConcurrentRequests)
        {
            return ModelAccessDecision.Deny(ModelAccessDenial.ConcurrencyLimitReached);
        }

        return ModelAccessDecision.Allow();
    }
}
