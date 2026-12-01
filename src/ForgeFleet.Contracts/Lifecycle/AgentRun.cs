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
    /// Applies a transition, rejecting edges that the state machine does not permit.
    /// Returns false instead of throwing so callers running under at-least-once
    /// delivery can treat a duplicate as a no-op. SPEC §11.2, §16.4.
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

    public void SetOutcome(AgentRunOutcome outcome, DateTimeOffset now)
    {
        Outcome = outcome;
        FinishedAt ??= now;
    }

    /// <summary>True when the run must stop and preserve results because its own deadline passed.</summary>
    public bool IsPastDeadline(DateTimeOffset now) => now >= Deadline;
}
