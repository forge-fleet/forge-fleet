namespace ForgeFleet.LlmGateway.Persistence;

/// <summary>
/// One live request slot, as a database row with its own expiry. The row is what replaces the
/// old <c>InFlight</c> counter: a claim whose process died stops counting when its lease passes,
/// instead of holding the attempt hostage forever. SPEC §15.2, ADR-0012.
/// </summary>
public sealed class GrantClaimRecord
{
    /// <summary>Opaque handle returned to the caller and required to release or extend the claim.</summary>
    public required string ClaimId { get; set; }

    /// <summary>Owning grant. A claim never outlives the grant it belongs to.</summary>
    public required string TokenHash { get; set; }

    /// <summary>Instant the claim stops counting unless its owner renews it.</summary>
    public required DateTimeOffset ExpiresAt { get; set; }
}
