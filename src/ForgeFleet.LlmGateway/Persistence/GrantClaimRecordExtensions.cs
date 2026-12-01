using ForgeFleet.Contracts.Llm;

namespace ForgeFleet.LlmGateway.Persistence;

/// <summary>
/// Maps live claim rows to the immutable lease snapshot the pure rules operate on. Kept off the
/// store so the translation from row to value is a single, obvious place. SPEC §15.2.
/// </summary>
public static class GrantClaimRecordExtensions
{
    public static InFlightLeaseSet ToLeaseSet(this IEnumerable<GrantClaimRecord> claims) =>
        new(claims.Select(claim => new InFlightLease(claim.ClaimId, claim.ExpiresAt)));
}
