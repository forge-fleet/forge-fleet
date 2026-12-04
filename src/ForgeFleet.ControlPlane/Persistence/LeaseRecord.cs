namespace ForgeFleet.ControlPlane.Persistence;

/// <summary>
/// The persisted <c>Lease</c> row from SPEC §10. One row per grant of a run to a worker, kept after
/// it ends so the history shows who held the run and at which epoch. SPEC §11.3.
/// </summary>
/// <remarks>
/// The unique index on <c>RunId</c> filtered to <c>"EndedAt" IS NULL</c> is what makes "at most one
/// held lease per run" a database guarantee rather than a claim transaction's assumption. Ending a
/// lease is therefore a precondition of inserting the next one, and both happen in the claiming
/// transaction. ADR-0021.
/// </remarks>
public sealed class LeaseRecord
{
    public string LeaseId { get; set; } = null!;
    public string RunId { get; set; } = null!;
    public string AttemptId { get; set; } = null!;
    public string WorkerId { get; set; } = null!;

    /// <summary>The run's fencing epoch at grant time. Every later write must present it. SPEC §11.3.</summary>
    public long LeaseEpoch { get; set; }

    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset HeartbeatAt { get; set; }

    /// <summary>Null while held. Set when the lease expires or is released.</summary>
    public DateTimeOffset? EndedAt { get; set; }

    public ForgeFleet.Contracts.Lifecycle.Lease ToDomain() => new()
    {
        LeaseId = LeaseId,
        RunId = RunId,
        AttemptId = AttemptId,
        WorkerId = WorkerId,
        LeaseEpoch = LeaseEpoch,
        ExpiresAt = ExpiresAt,
        HeartbeatAt = HeartbeatAt,
        EndedAt = EndedAt,
    };
}
