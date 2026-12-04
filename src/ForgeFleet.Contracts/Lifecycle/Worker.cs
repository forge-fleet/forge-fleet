namespace ForgeFleet.Contracts.Lifecycle;

/// <summary>
/// A registered worker: the platform's record of one process that may be offered runs. SPEC §10 names
/// <c>Worker</c> as a platform entity; this is the type that carries it.
/// </summary>
/// <remarks>
/// Registration is not decoration: a lease claim is refused to a worker the Control Plane cannot
/// vouch for, so "is this worker ready" has to be one rule both sides agree on. It is
/// <see cref="IsReadyAt"/>, deliberately a pure function over the row and the configured timeout, so
/// the Control Plane's decision and the Worker's own expectation cannot drift (SPEC §19, ADR-0025).
/// <para>
/// <see cref="State"/> is the platform's verdict, not the worker's claim: a worker asks to be
/// <see cref="WorkerState.Draining"/> on shutdown, and a reconciler may set
/// <see cref="WorkerState.Unready"/>; a worker never marks itself ready again without a fresh
/// registration (ADR-0025).
/// </para>
/// </remarks>
public sealed record Worker
{
    public required string WorkerId { get; init; }

    /// <summary>When this worker first registered. Kept across refreshes, so a restart is not a new worker.</summary>
    public required DateTimeOffset RegisteredAt { get; init; }

    /// <summary>
    /// When the worker last proved it was alive. Registration and every heartbeat move it, so a
    /// worker whose process died stops being ready when the timeout passes (SPEC §19).
    /// </summary>
    public required DateTimeOffset LastHeartbeatAt { get; init; }

    public WorkerState State { get; init; } = WorkerState.Ready;

    /// <summary>
    /// What this worker (not the agent runtime) says it can offer — for example <c>kubernetes</c> or
    /// <c>buildkit</c>. Advertised, never assumed, and deliberately distinct from
    /// <see cref="Runtime.RuntimeCapabilities"/> (SPEC §16.7).
    /// </summary>
    public IReadOnlyList<string> Capabilities { get; init; } = [];

    /// <summary>
    /// The egress policy revision the worker has applied, or <see langword="null"/> until a policy
    /// exists. A future reconciler compares it to desired state; nothing reads it yet (SPEC §18).
    /// </summary>
    public long? EgressPolicyRevision { get; init; }

    /// <summary>
    /// Whether the platform may hand this worker a new lease at <paramref name="now"/>: the declared
    /// state is <see cref="WorkerState.Ready"/> and the heartbeat is strictly inside
    /// <paramref name="heartbeatTimeout"/>. At the timeout instant the worker is already stale, the
    /// same boundary <see cref="Lease.IsLiveAt"/> uses. SPEC §19, ADR-0025.
    /// </summary>
    public bool IsReadyAt(DateTimeOffset now, TimeSpan heartbeatTimeout) =>
        ReadinessAt(now, heartbeatTimeout) is WorkerReadiness.Ready;

    /// <summary>
    /// The reason behind <see cref="IsReadyAt"/>, so the Control Plane can refuse a claim with a name
    /// instead of a bare "no". It cannot return <see cref="WorkerReadiness.NotRegistered"/>: that is
    /// decided by the absence of a row, before this type exists.
    /// </summary>
    /// <remarks>
    /// The declared state is checked before liveness, because it is the more specific fact: a worker
    /// that asked to drain is <c>Draining</c> even if its heartbeat has also aged out, and telling an
    /// operator "draining" is more useful than "expired". Both refuse new work either way.
    /// </remarks>
    public WorkerReadiness ReadinessAt(DateTimeOffset now, TimeSpan heartbeatTimeout)
    {
        if (heartbeatTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(heartbeatTimeout),
                heartbeatTimeout,
                "A heartbeat timeout must be positive, or every registered worker would be born stale.");
        }

        if (State is WorkerState.Draining)
        {
            return WorkerReadiness.Draining;
        }

        if (State is WorkerState.Unready)
        {
            return WorkerReadiness.Unready;
        }

        return now < LastHeartbeatAt + heartbeatTimeout
            ? WorkerReadiness.Ready
            : WorkerReadiness.HeartbeatExpired;
    }

    /// <summary>
    /// A copy that recorded a heartbeat at <paramref name="now"/>. Heartbeating never changes the
    /// state: a draining worker keeps draining, and only registration returns it to <c>Ready</c>.
    /// </summary>
    public Worker BeatAt(DateTimeOffset now) => this with { LastHeartbeatAt = now };
}
