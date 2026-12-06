namespace ForgeFleet.Contracts.Audit;

/// <summary>
/// One durable record of an authorization decision (SPEC §10): who asked, for which capability, what
/// the verdict was, what it was about, and why. Both halves are recorded — an allow as well as a
/// refusal — so an operator can answer "why was this permitted" as well as LC-08's "why was it
/// refused". SPEC §9.1, §10, LC-08.
/// </summary>
/// <remarks>
/// The row carries no task, agent, or payload. A refusal can be aimed at another project's run, so the
/// target is only its identity — never content the caller was not authorized to see. Secrets and raw
/// prompt data never enter this table (SPEC §10, §16.11).
/// </remarks>
public sealed record AuditEvent
{
    /// <summary>A key this platform mints, so it is an integer rather than a name. SPEC §10.</summary>
    public required long AuditEventId { get; init; }

    /// <summary>
    /// The caller's project, when its token names one the caller owns. <see langword="null"/> when it names
    /// none — a token refused before its claim could be proved — so the row is still recorded under the
    /// actor rather than dropped. An unauthenticated caller writes no row at all: it is challenged `401`
    /// before any decision, so the trail never holds an anonymous attempt (ADR-0034).
    /// </summary>
    public long? ProjectId { get; init; }

    /// <summary>
    /// The authenticated actor that asked. Nullable because it is a contract field, but every writer today
    /// is reachable only with an authenticated principal (ADR-0034).
    /// </summary>
    public required string? ActorId { get; init; }

    /// <summary>The capability the action required, or <see langword="null"/> when no policy was mapped.</summary>
    public required string? Capability { get; init; }

    public required AuditDecision Decision { get; init; }

    /// <summary>The run or attempt the decision concerned, or <see cref="AuditTarget.None"/>.</summary>
    public required AuditTarget Target { get; init; }

    /// <summary>One of <see cref="AuditDecisionReason"/>; the stable value a client branches on.</summary>
    public required string Reason { get; init; }

    public required DateTimeOffset OccurredAt { get; init; }

    /// <summary>Whether the caller was allowed to act.</summary>
    public bool IsAllowed => Decision is AuditDecision.Allowed;
}
