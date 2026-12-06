using ForgeFleet.Contracts.Audit;

namespace ForgeFleet.ControlPlane.Persistence;

/// <summary>
/// The persisted <c>AuditEvent</c> row from SPEC §10. It carries the decision's identity and verdict but
/// no run content: a refusal may name a run in another project, so the row holds the target's id and
/// nothing an operator would have to be authorized to read. SPEC §10, §16.11, LC-08.
/// </summary>
public sealed class AuditEventRecord
{
    /// <summary>Database-assigned identity: a key this platform mints, so it is an integer. SPEC §10.</summary>
    public long AuditEventId { get; set; }

    /// <summary>
    /// The caller's project when its token names one it owns, or <see langword="null"/> when it names none.
    /// Not a foreign key: an audit row must outlive the project and the run it records. SPEC §10.
    /// </summary>
    public long? ProjectId { get; set; }

    /// <summary>
    /// The authenticated actor. An unauthenticated caller is challenged `401` before any decision and
    /// writes no row, so every writer supplies this (ADR-0034).
    /// </summary>
    public string? ActorId { get; set; }

    /// <summary>The capability the action required, or <see langword="null"/> when no policy was mapped.</summary>
    public string? Capability { get; set; }

    public AuditDecision Decision { get; set; }

    /// <summary>The run the decision concerned, if the action named one. No foreign key: a refusal may
    /// name a run in another project, and an audit row must outlive the run it records. SPEC §10.</summary>
    public long? RunId { get; set; }

    /// <summary>An external identity the Gateway mints, so text rather than a key. SPEC §10.</summary>
    public string? AttemptId { get; set; }

    /// <summary>One of <see cref="AuditDecisionReason"/>; the stable value a query branches on.</summary>
    public string Reason { get; set; } = null!;

    public DateTimeOffset OccurredAt { get; set; }

    public AuditEvent ToDomain() => new()
    {
        AuditEventId = AuditEventId,
        ProjectId = ProjectId,
        ActorId = ActorId,
        Capability = Capability,
        Decision = Decision,
        Target = new AuditTarget { RunId = RunId, AttemptId = AttemptId },
        Reason = Reason,
        OccurredAt = OccurredAt,
    };
}
