using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.Contracts.Llm;

namespace ForgeFleet.LlmGateway;

/// <summary>
/// The store's answer to a claim attempt: the policy decision, the handle that must be passed back
/// to release the slot, and — for an allowed claim — the budget state after the reservation the
/// claim took. A handle exists exactly when the claim was allowed, so a refused request can never
/// release a slot it does not own. SPEC §15.2, ADR-0015.
/// </summary>
public readonly record struct RequestClaim
{
    private RequestClaim(ModelAccessDecision decision, string? claimId, RunBudgetState reservedState)
    {
        Decision = decision;
        ClaimId = claimId;
        ReservedState = reservedState;
    }

    public ModelAccessDecision Decision { get; }

    /// <summary>The lease handle for an allowed claim; null when the claim was refused.</summary>
    public string? ClaimId { get; }

    /// <summary>
    /// The grant's budget after the claim's reservation. It is the empty state for a refusal, which
    /// is never read because a refusal carries no claim.
    /// </summary>
    public RunBudgetState ReservedState { get; }

    public bool IsAllowed => Decision.IsAllowed;

    public ModelAccessDenial Denial => Decision.Denial;

    public static RequestClaim Allow(string claimId, RunBudgetState reservedState)
    {
        ArgumentException.ThrowIfNullOrEmpty(claimId);
        ArgumentNullException.ThrowIfNull(reservedState);
        return new RequestClaim(ModelAccessDecision.Allow(), claimId, reservedState);
    }

    public static RequestClaim Deny(ModelAccessDenial denial) =>
        new(ModelAccessDecision.Deny(denial), null, new RunBudgetState());
}
