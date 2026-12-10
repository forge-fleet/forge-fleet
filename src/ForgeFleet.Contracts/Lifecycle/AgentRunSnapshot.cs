namespace ForgeFleet.Contracts.Lifecycle;

/// <summary>
/// The persisted facts of a run, as a value. <see cref="AgentRun"/> holds the same data but hides
/// its setters so the state machine is the only way to move a run; a store needs a way to put the
/// data back without that being a second, unchecked mutation path. Bundling the fields here keeps
/// that reconstruction to one parameter instead of fifteen.
/// </summary>
/// <remarks>
/// Deliberately not the persistence row. A store maps its own row to this snapshot, so
/// `Contracts` stays free of any schema concern (ADR-0001, ADR-0004).
/// </remarks>
public sealed record AgentRunSnapshot
{
    public required long RunId { get; init; }
    public required long ProjectId { get; init; }
    public required long TaskId { get; init; }
    public required long RequirementsRevision { get; init; }
    public required string RepositoryUrl { get; init; }
    public required string Branch { get; init; }
    public required string Instruction { get; init; }
    public required string AgentId { get; init; }
    public required string AttemptId { get; init; }
    public string? WorkspaceId { get; init; }
    public string? RuntimeSessionId { get; init; }

    public AgentRunState State { get; init; } = AgentRunState.Pending;
    public AgentRunOutcome? Outcome { get; init; }
    public CleanupStatus CleanupStatus { get; init; } = CleanupStatus.Pending;

    /// <summary>
    /// When cleanup reached <c>Succeeded</c>, or null while it has not. Persisted so cleanup lag is
    /// reported from a recorded instant rather than guessed at. SPEC §16.11, §19.2.
    /// </summary>
    public DateTimeOffset? CleanupCompletedAt { get; init; }

    public long Version { get; init; }
    public long LeaseEpoch { get; init; }
    public DateTimeOffset Deadline { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? StartedAt { get; init; }
    public DateTimeOffset? FinishedAt { get; init; }

    /// <summary>
    /// Why the platform ordered termination, or null when it is ending for another reason
    /// (an operator command, or a startup failure). SPEC §11.2, §16.5.
    /// </summary>
    public RunTerminationReason? TerminationReason { get; init; }

    /// <summary>The instant a platform-ordered graceful shutdown must be finished regardless of the agent.</summary>
    public DateTimeOffset? GraceExpiresAt { get; init; }

    /// <summary>
    /// The attempt credential metadata the Control Plane records about the run: when it expires and the
    /// limits it carries. Held on the domain snapshot rather than read from the persistence row, so a
    /// service can report or act on a run without the store handing back a database class. The raw token
    /// is never here — only what the platform persists (ADR-0026).
    /// </summary>
    public AttemptCredentialMetadata? Credential { get; init; }

    /// <summary>
    /// The run's GitHub App installation token in its sealed form, or <see langword="null"/> when none was
    /// minted — a run with no repository binding, or one created before this surface existed. ADR-0039.
    /// </summary>
    public GitHubInstallationCredential? GitHubCredential { get; init; }
}
