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
    public long LeaseEpoch { get; init; }

    public DateTimeOffset Deadline { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? StartedAt { get; private set; }
    public DateTimeOffset? FinishedAt { get; private set; }

    public RunBudget Budget { get; init; } = RunBudget.Unlimited;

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

    public void SetOutcome(AgentRunOutcome outcome, DateTimeOffset now)
    {
        Outcome = outcome;
        FinishedAt ??= now;
    }

    /// <summary>True when the run must stop and preserve results because its own deadline passed.</summary>
    public bool IsPastDeadline(DateTimeOffset now) => now >= Deadline;
}
