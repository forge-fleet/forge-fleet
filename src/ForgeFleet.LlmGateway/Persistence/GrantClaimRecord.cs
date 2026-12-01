namespace ForgeFleet.LlmGateway.Persistence;

/// <summary>
/// One live request slot, as a database row with its own expiry. The row is what replaces the
/// old <c>InFlight</c> counter: a claim whose process died stops counting when its lease passes,
/// instead of holding the attempt hostage forever. SPEC §15.2, ADR-0012.
/// </summary>
/// <remarks>
/// The row also remembers what the request reserved. Previously the amounts lived only on the grant
/// row with no expiry, so a crash between reserve and settle consumed the attempt's budget forever.
/// Now the reservation is returned once the claim is genuinely abandoned — a hold past its lease,
/// so a request that outlived its lease can still settle. ADR-0015, ADR-0017.
/// </remarks>
public sealed class GrantClaimRecord
{
    /// <summary>Opaque handle returned to the caller and required to release or extend the claim.</summary>
    public required string ClaimId { get; set; }

    /// <summary>Owning grant. A claim never outlives the grant it belongs to.</summary>
    public required string TokenHash { get; set; }

    /// <summary>Instant the claim stops counting unless its owner renews it.</summary>
    public required DateTimeOffset ExpiresAt { get; set; }

    /// <summary>Input budget this claim holds; returned when it settles or is abandoned. SPEC §15.2.</summary>
    public long ReservedInput { get; set; }

    /// <summary>Output budget this claim holds; returned when it settles or is abandoned. SPEC §15.2.</summary>
    public long ReservedOutput { get; set; }

    /// <summary>
    /// The request slot this claim also reserves. Always one, and stored rather than assumed so a
    /// claim's contribution to <c>OutstandingRequestReservations</c> is released by the same value
    /// that added it. SPEC §15.2, ADR-0015.
    /// </summary>
    public int ReservedRequests { get; set; }
}
