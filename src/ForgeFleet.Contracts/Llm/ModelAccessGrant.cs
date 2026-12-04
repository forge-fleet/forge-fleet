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
    /// Whether this credential may spend the finalization reserve. An ordinary token — the one the
    /// agent holds — cannot, so the reserve stays unreachable to it. Only the finalization token,
    /// minted on the run's transition to finalizing, can. SPEC §15.2.
    /// </summary>
    public GrantScope Scope { get; init; } = GrantScope.Ordinary;

    /// <summary>True when this credential may reserve against the finalization reserve. SPEC §15.2.</summary>
    public bool MayUseFinalizationReserve => Scope == GrantScope.Finalization;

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
        Scope = Scope,
        RevokedAt = revokedAt,
    };

    /// <summary>
    /// A copy scoped to the credential that presented the request, rather than to the grant row's
    /// own token. One attempt has two credentials over one ledger — an ordinary token and, once it
    /// is finalizing, a finalization token — so the snapshot a request is admitted against must
    /// carry that credential's hash, scope, and revocation, not the grant row's.
    /// <para>
    /// <paramref name="requestLimit"/> is this credential's own request allowance, not the attempt's
    /// overall ceiling. The attempt-wide limit lives on the grant row and is enforced in the same
    /// transaction that admits the request, so neither credential can exceed it. An ordinary
    /// credential carries the attempt's limit — ordinary work is the only work there is until
    /// finalization — and a finalization credential carries the allowance the operator asked for,
    /// which the grant row widens to <em>ordinary + finalization</em> so the total stays the
    /// ceiling. SPEC §15.2, ADR-0018, ADR-0019.
    /// </para>
    /// </summary>
    public ModelAccessGrant WithCredential(
        string tokenHash,
        GrantScope scope,
        int requestLimit,
        DateTimeOffset? revokedAt) => new()
        {
            AttemptId = AttemptId,
            TokenHash = tokenHash,
            AllowedModels = AllowedModels,
            ExpiresAt = ExpiresAt,
            RequestLimit = requestLimit,
            MaxConcurrentRequests = MaxConcurrentRequests,
            Scope = scope,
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
