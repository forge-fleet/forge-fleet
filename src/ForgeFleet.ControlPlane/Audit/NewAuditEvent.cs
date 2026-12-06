using ForgeFleet.Contracts.Audit;

namespace ForgeFleet.ControlPlane.Audit;

/// <summary>
/// The store's input for one audit row: a decision the endpoint or the authorization pipeline already
/// reached, with no identity of its own yet. Deliberately separate from <see cref="AuditEvent"/> so the
/// persistence layer never sees a key this platform has not yet minted. SPEC §10.
/// </summary>
public sealed record NewAuditEvent
{
    /// <summary>The caller's owned project, or <see langword="null"/> when its token names none. SPEC §10, ADR-0030.</summary>
    public long? ProjectId { get; init; }

    /// <summary>
    /// The authenticated actor. An unauthenticated caller is challenged `401` before any decision and
    /// writes no row, so every writer supplies this (ADR-0034).
    /// </summary>
    public string? ActorId { get; init; }

    /// <summary>The capability the action required, or <see langword="null"/> when no policy was mapped.</summary>
    public string? Capability { get; init; }

    public required AuditDecision Decision { get; init; }

    /// <summary>The run or attempt the decision concerned, or <see cref="AuditTarget.None"/>.</summary>
    public required AuditTarget Target { get; init; }

    /// <summary>One of <see cref="AuditDecisionReason"/>.</summary>
    public required string Reason { get; init; }

    public required DateTimeOffset OccurredAt { get; init; }
}
