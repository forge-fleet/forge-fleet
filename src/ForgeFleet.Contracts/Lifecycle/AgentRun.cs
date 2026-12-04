namespace ForgeFleet.Contracts.Lifecycle;

/// <summary>
/// Execution state of one attempt. SPEC §10, §11.2.
/// </summary>
public sealed class AgentRun
{
    public required string RunId { get; init; }
    public required string TaskId { get; init; }
    public required string AgentId { get; init; }
    public required string AttemptId { get; init; }
    public string? WorkspaceId { get; init; }

    /// <summary>Runtime session handle, when the runtime can supply one. Never trusted as authority.</summary>
    public string? RuntimeSessionId { get; set; }

    public AgentRunState State { get; private set; } = AgentRunState.Pending;
    public AgentRunOutcome? Outcome { get; private set; }
    public CleanupStatus CleanupStatus { get; set; } = CleanupStatus.Pending;

    /// <summary>Optimistic concurrency token. Commands carry the version they were written against. SPEC §12.3.</summary>
    public long Version { get; private set; }

    /// <summary>Fencing epoch. Results from a lower epoch are rejected. SPEC §11.3.</summary>
    public long LeaseEpoch { get; private set; }

    public DateTimeOffset Deadline { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? StartedAt { get; private set; }
    public DateTimeOffset? FinishedAt { get; private set; }

    public RunBudget Budget { get; init; } = RunBudget.Unlimited;

    /// <summary>
    /// A run that has just been accepted and not yet assigned: <see cref="AgentRunState.Pending"/>,
    /// version 0, and no lease. The server picks every field the client must not choose, so the
    /// create endpoint has no way to persist a caller-supplied state, version, or fencing epoch.
    /// SPEC §9.1, §11.2, §12.3.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="deadline"/> is not after <paramref name="createdAt"/>. Every attempt has a
    /// bounded lifetime, so a run that is born expired is a caller bug rather than a state.
    /// SPEC §3.
    /// </exception>
    public static AgentRun Create(
        string runId,
        string taskId,
        string agentId,
        string attemptId,
        DateTimeOffset deadline,
        DateTimeOffset createdAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        ArgumentException.ThrowIfNullOrWhiteSpace(attemptId);

        if (deadline <= createdAt)
        {
            throw new ArgumentOutOfRangeException(
                nameof(deadline),
                deadline,
                "A run's deadline must be after its creation time; every attempt has a bounded lifetime. SPEC §3.");
        }

        return new AgentRun
        {
            RunId = runId,
            TaskId = taskId,
            AgentId = agentId,
            AttemptId = attemptId,
            Deadline = deadline,
            CreatedAt = createdAt,
        };
    }

    /// <summary>
    /// Rebuilds a run from persisted state. Used by a store when loading a row; every other
    /// caller should let <see cref="TryTransition"/> move the run, so the fields with private
    /// setters stay writable only through the state machine.
    /// </summary>
    public static AgentRun Restore(AgentRunSnapshot snapshot, RunBudget? budget = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        return new AgentRun
        {
            RunId = snapshot.RunId,
            TaskId = snapshot.TaskId,
            AgentId = snapshot.AgentId,
            AttemptId = snapshot.AttemptId,
            WorkspaceId = snapshot.WorkspaceId,
            RuntimeSessionId = snapshot.RuntimeSessionId,
            State = snapshot.State,
            Outcome = snapshot.Outcome,
            CleanupStatus = snapshot.CleanupStatus,
            Version = snapshot.Version,
            LeaseEpoch = snapshot.LeaseEpoch,
            Deadline = snapshot.Deadline,
            CreatedAt = snapshot.CreatedAt,
            StartedAt = snapshot.StartedAt,
            FinishedAt = snapshot.FinishedAt,
            Budget = budget ?? RunBudget.Unlimited,
        };
    }

    /// <summary>
    /// Applies a transition, rejecting edges that the state machine does not permit.
    /// Returns false instead of throwing so callers running under at-least-once delivery can
    /// treat a duplicate as a no-op. SPEC §11.2, §16.4.
    /// </summary>
    public bool TryTransition(AgentRunState to, DateTimeOffset now)
    {
        if (!AgentRunTransitions.CanTransition(State, to))
        {
            return false;
        }

        if (to == AgentRunState.Running && StartedAt is null)
        {
            StartedAt = now;
        }

        if (to == AgentRunState.Finished)
        {
            FinishedAt = now;
        }

        State = to;
        Version++;
        return true;
    }

    /// <summary>
    /// Advances the concurrency token for an accepted command that records an instruction
    /// without moving the run to another state, such as a steer. A command written against the
    /// pre-acceptance view then conflicts instead of being applied on a stale one.
    /// SPEC §12.3, §16.4.
    /// </summary>
    internal void AdvanceVersion() => Version++;

    /// <summary>
    /// Advances the fencing epoch and returns it, which is what a granted lease carries. Only the
    /// lease grant path calls this, in the same transaction that inserts the lease and moves
    /// <c>Pending → Starting</c>, so a holder's epoch is never handed out twice. A write presented
    /// under any other epoch is refused. SPEC §11.3, ADR-0021.
    /// </summary>
    /// <remarks>
    /// The epoch lives on the run rather than on a counter table because it is the run's own fence:
    /// the current holder is whoever presents the run's epoch with a live lease. Advancing it is
    /// therefore a run mutation and belongs here, next to the transition table, instead of being a
    /// number the store increments on a row it happens to hold.
    /// </remarks>
    public long AdvanceLeaseEpoch() => ++LeaseEpoch;

    public void SetOutcome(AgentRunOutcome outcome, DateTimeOffset now)
    {
        Outcome = outcome;
        FinishedAt ??= now;
    }

    /// <summary>True when the run must stop and preserve results because its own deadline passed.</summary>
    public bool IsPastDeadline(DateTimeOffset now) => now >= Deadline;
}
