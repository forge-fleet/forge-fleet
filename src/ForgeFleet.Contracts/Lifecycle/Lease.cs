namespace ForgeFleet.Contracts.Lifecycle;

/// <summary>
/// One worker's right to act on one run, for a bounded time, at one fencing epoch. SPEC §10, §11.3.
/// </summary>
/// <remarks>
/// A lease is data, not a lock: nothing is held open between requests. It expires on its own, so a
/// worker that stops heartbeating loses the run without an operator doing anything, and the next
/// claim picks up the run at a higher <see cref="LeaseEpoch"/>. The epoch, not the lease id, is the
/// authority a write is judged by, which is why <see cref="CheckWrite"/> needs the run's current
/// epoch as well as the presented one. ADR-0021.
/// </remarks>
public sealed record Lease
{
    public required string LeaseId { get; init; }
    public required string RunId { get; init; }
    public required string AttemptId { get; init; }
    public required string WorkerId { get; init; }

    /// <summary>
    /// The run's fencing epoch this grant was minted at. A later claim increments the run's epoch,
    /// so this value is what the holder must present on every call. SPEC §11.3.
    /// </summary>
    public required long LeaseEpoch { get; init; }

    /// <summary>The instant the lease lapses unless it is renewed first.</summary>
    public required DateTimeOffset ExpiresAt { get; init; }

    /// <summary>When the holder last proved it was alive: grant time for a fresh lease.</summary>
    public required DateTimeOffset HeartbeatAt { get; init; }

    /// <summary>
    /// When the lease stopped being held, either by expiring or by being released. Null while it is
    /// held, which is also what makes "at most one held lease per run" a database constraint.
    /// </summary>
    public DateTimeOffset? EndedAt { get; init; }

    /// <summary>
    /// True while this grant is in force. At the expiry instant it has already lapsed, so a
    /// heartbeat must renew strictly before <see cref="ExpiresAt"/> to keep the run. SPEC §11.3.
    /// </summary>
    public bool IsLiveAt(DateTimeOffset now) => EndedAt is null && now < ExpiresAt;

    /// <summary>
    /// Whether a write presented under (<paramref name="workerId"/>, <paramref name="presentedEpoch"/>)
    /// may act on this lease at <paramref name="now"/>. Both the Control Plane and the Worker decide
    /// this with the same function so they cannot disagree about who owns a run. SPEC §11.3.
    /// </summary>
    /// <param name="currentRunEpoch">
    /// The run's current <see cref="AgentRun.LeaseEpoch"/>. It is the authority rather than this
    /// row's epoch: once the run moves past the epoch a lease was minted at, that lease is
    /// superseded even if its own row still looks intact.
    /// </param>
    public LeaseFence CheckWrite(
        long currentRunEpoch,
        string workerId,
        long presentedEpoch,
        DateTimeOffset now)
    {
        // Ownership first: a different worker learns nothing about the run's epoch from this answer.
        if (!string.Equals(WorkerId, workerId, StringComparison.Ordinal))
        {
            return LeaseFence.WrongWorker;
        }

        if (presentedEpoch != currentRunEpoch || LeaseEpoch != currentRunEpoch)
        {
            return LeaseFence.StaleEpoch;
        }

        return IsLiveAt(now) ? LeaseFence.Accepted : LeaseFence.Lapsed;
    }

    /// <summary>
    /// A copy of this lease renewed to expire <paramref name="duration"/> after
    /// <paramref name="now"/>. The epoch is unchanged: renewing keeps the same grant of authority.
    /// </summary>
    public Lease Renew(DateTimeOffset now, TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(duration),
                duration,
                "A lease must be renewed for a positive duration, or it would be granted already lapsed.");
        }

        return this with { HeartbeatAt = now, ExpiresAt = now + duration };
    }
}
