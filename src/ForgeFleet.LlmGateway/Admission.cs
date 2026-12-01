using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.LlmGateway;

/// <summary>
/// The result of admitting a request: either a refusal the caller returns unchanged, or a live
/// <see cref="RequestScope"/> together with the budget state left after its reservation. The two
/// cases are different types so <see cref="GatewayService.CompleteAsync"/> has no branch that could
/// forward without a scope, and therefore without a reserved budget. SPEC §15.2.
/// </summary>
/// <remarks>
/// Modelled as a closed hierarchy rather than one record with nullable members: a nullable
/// <c>Scope</c> forces every caller to prove it non-null, and the proof is exactly the invariant the
/// type should carry. This mirrors <see cref="CommandApplyResult"/> in Contracts.
/// </remarks>
internal abstract record Admission
{
    private Admission()
    {
    }

    /// <summary>A refusal to return unchanged. No scope exists, so nothing needs releasing.</summary>
    public sealed record Refused(GatewayOutcome Outcome) : Admission;

    /// <summary>
    /// An admitted request. <see cref="ReservedState"/> is the budget after the reservation and is the
    /// source of the remaining-token headers; the scope owns the claim and must be disposed.
    /// </summary>
    public sealed record Admitted(RequestScope Scope, RunBudgetState ReservedState) : Admission;
}
