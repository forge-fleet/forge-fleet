using ForgeFleet.Contracts.Llm;

namespace ForgeFleet.LlmGateway;

/// <summary>
/// The store's answer to a claim attempt: the policy decision plus the lease handle that must be
/// passed back to release the slot. A handle exists exactly when the claim was allowed, so a
/// refused request can never release a slot it does not own. SPEC §15.2.
/// </summary>
public readonly record struct RequestClaim
{
    private RequestClaim(ModelAccessDecision decision, string? claimId)
    {
        Decision = decision;
        ClaimId = claimId;
    }

    public ModelAccessDecision Decision { get; }

    /// <summary>The lease handle for an allowed claim; null when the claim was refused.</summary>
    public string? ClaimId { get; }

    public bool IsAllowed => Decision.IsAllowed;

    public ModelAccessDenial Denial => Decision.Denial;

    public static RequestClaim Allow(string claimId)
    {
        ArgumentException.ThrowIfNullOrEmpty(claimId);
        return new RequestClaim(ModelAccessDecision.Allow(), claimId);
    }

    public static RequestClaim Deny(ModelAccessDenial denial) =>
        new(ModelAccessDecision.Deny(denial), null);
}
