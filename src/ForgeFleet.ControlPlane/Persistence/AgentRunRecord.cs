using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.ControlPlane.Persistence;

/// <summary>
/// The persisted AgentRun row from SPEC §10, shaped by the schema rather than the domain.
/// Separate from <see cref="AgentRun"/>, which carries behavior and no persistence concerns.
/// </summary>
/// <remarks>
/// <see cref="RunBudget"/> is deliberately not mapped here. Budget accounting is mutated by the
/// LLM Gateway (SPEC §15.2) while this row is mutated by the Control Plane; one shared row would
/// make both services contend on the same optimistic version, so an ordinary budget update would
/// surface as a lost lifecycle command. The Gateway owns a budget row keyed by RunId instead.
/// That row is not part of this milestone, so no budget columns exist yet.
/// </remarks>
public sealed class AgentRunRecord
{
    public long RunId { get; set; }

    /// <summary>
    /// The project the run belongs to. It is derived from the authenticated identity at create time and
    /// never from the request body, and every operator read filters on it so one project cannot see
    /// another's runs ([ADR-0030](../../../../docs/adr/0030-project-binding-and-scoped-run-reads.md)). SPEC §10, §9.1.
    /// </summary>
    public long ProjectId { get; set; }

    public long TaskId { get; set; }
    public long RequirementsRevision { get; set; }
    public string RepositoryUrl { get; set; } = null!;
    public string Branch { get; set; } = null!;
    public string Instruction { get; set; } = null!;
    public string AgentId { get; set; } = null!;
    public string AttemptId { get; set; } = null!;
    public string? WorkspaceId { get; set; }
    public string? RuntimeSessionId { get; set; }

    public AgentRunState State { get; set; }
    public AgentRunOutcome? Outcome { get; set; }
    public CleanupStatus CleanupStatus { get; set; }

    /// <summary>
    /// When cleanup reached <c>Succeeded</c>, or null while it has not. Persisted so the cleanup-lag metric
    /// measures a recorded instant rather than rendering an unfinished reclaim as zero. SPEC §16.11, §19.2.
    /// </summary>
    public DateTimeOffset? CleanupCompletedAt { get; set; }

    /// <summary>Optimistic concurrency token, guarded by <c>WHERE Version = @expected</c>. SPEC §12.3.</summary>
    public long Version { get; set; }

    public long LeaseEpoch { get; set; }
    public DateTimeOffset Deadline { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }

    /// <summary>
    /// The highest event sequence the retention sweep has deleted for this run, or null when no event
    /// has aged out. It is the marker that lets a history read say "history expires" instead of
    /// returning an empty list, and it keeps <see cref="AgentEventLog.NextSequenceAsync"/> above a
    /// deleted number after every row is gone. SPEC §12.3, §16.11, ADR-0042.
    /// </summary>
    public long? EventHistoryPrunedThroughSequence { get; set; }

    /// <summary>
    /// Why the platform ordered the run stopped, when it did so without an operator command. Null for a
    /// run an operator ended, which already carries its own outcome. Stored so a later pass — possibly in
    /// another instance — knows which outcome to stamp on <c>Finished</c>. SPEC §11.2, §16.5.
    /// </summary>
    public RunTerminationReason? TerminationReason { get; set; }

    /// <summary>
    /// The bound on a graceful shutdown, set when the run enters <c>Finalizing</c> or <c>Terminating</c>.
    /// A pass that finds the bound passed finishes the run rather than waiting on an agent that may never
    /// report back. SPEC §11.2.
    /// </summary>
    public DateTimeOffset? GraceExpiresAt { get; set; }
    public DateTimeOffset? CredentialExpiresAt { get; set; }
    public int? CredentialRequestLimit { get; set; }
    public int? CredentialMaxConcurrentRequests { get; set; }
    public long? CredentialInputTokenLimit { get; set; }
    public long? CredentialOutputTokenLimit { get; set; }

    /// <summary>
    /// The run's GitHub App installation token, sealed under a key the database does not hold, and the
    /// instant GitHub stops accepting it. Both null when no installation token was minted, and both cleared
    /// by the revoke that withdraws it. The plaintext is never here: a reader of this table, a backup, or a
    /// replica sees ciphertext only, and whoever can open it is the only party that can revoke the token,
    /// which is why it is kept at all (ADR-0039).
    /// </summary>
    public string? GitHubTokenCiphertext { get; set; }

    public DateTimeOffset? GitHubTokenExpiresAt { get; set; }

    /// <summary>
    /// The idempotency key of the request that created this row. Stored on the run rather than in a
    /// separate table because the unique index on <see cref="AttemptId"/> already makes "at most one
    /// run per attempt" a database guarantee, and the key is what distinguishes a retry from a
    /// different attempt at the same work. Null for a row written before run creation existed.
    /// SPEC §16.4.
    /// </summary>
    public string? CreateIdempotencyKey { get; set; }

    public AgentRun ToDomain() => AgentRun.Restore(new AgentRunSnapshot
    {
        RunId = RunId,
        ProjectId = ProjectId,
        TaskId = TaskId,
        RequirementsRevision = RequirementsRevision,
        RepositoryUrl = RepositoryUrl,
        Branch = Branch,
        Instruction = Instruction,
        AgentId = AgentId,
        AttemptId = AttemptId,
        WorkspaceId = WorkspaceId,
        RuntimeSessionId = RuntimeSessionId,
        State = State,
        Outcome = Outcome,
        CleanupStatus = CleanupStatus,
        CleanupCompletedAt = CleanupCompletedAt,
        Version = Version,
        LeaseEpoch = LeaseEpoch,
        Deadline = Deadline,
        CreatedAt = CreatedAt,
        StartedAt = StartedAt,
        FinishedAt = FinishedAt,
        TerminationReason = TerminationReason,
        GraceExpiresAt = GraceExpiresAt,
        Credential = ToCredential(),
        GitHubCredential = ToGitHubCredential(),
    });

    /// <summary>
    /// The credential metadata as one domain value, or <see langword="null"/> when no credential was
    /// recorded. Bundled so a service reads one domain property instead of five persistence columns.
    /// ADR-0026, ADR-0030.
    /// </summary>
    public AttemptCredentialMetadata? ToCredential() =>
        CredentialExpiresAt is null
            && CredentialRequestLimit is null
            && CredentialMaxConcurrentRequests is null
            && CredentialInputTokenLimit is null
            && CredentialOutputTokenLimit is null
            ? null
            : new AttemptCredentialMetadata(
                CredentialExpiresAt,
                CredentialRequestLimit,
                CredentialMaxConcurrentRequests,
                CredentialInputTokenLimit,
                CredentialOutputTokenLimit);

    /// <summary>
    /// The GitHub installation credential as one domain value, or <see langword="null"/> when the run holds
    /// no token. Like <see cref="ToCredential"/> it bundles the columns so a service reads one property.
    /// ADR-0039.
    /// </summary>
    public GitHubInstallationCredential? ToGitHubCredential() =>
        GitHubTokenCiphertext is null || GitHubTokenExpiresAt is not { } expiresAt
            ? null
            : new GitHubInstallationCredential(GitHubTokenCiphertext, expiresAt);

    public static AgentRunRecord FromDomain(AgentRun run) => FromDomain(run, createIdempotencyKey: null);

    /// <param name="createIdempotencyKey">
    /// The key of the create that persisted this row, or <see langword="null"/> for a row written
    /// outside the create path (a test seed, or a run created before this path existed).
    /// </param>
    public static AgentRunRecord FromDomain(AgentRun run, string? createIdempotencyKey) => new()
    {
        RunId = run.RunId,
        ProjectId = run.ProjectId,
        TaskId = run.TaskId,
        RequirementsRevision = run.RequirementsRevision,
        RepositoryUrl = run.RepositoryUrl,
        Branch = run.Branch,
        Instruction = run.Instruction,
        AgentId = run.AgentId,
        AttemptId = run.AttemptId,
        WorkspaceId = run.WorkspaceId,
        RuntimeSessionId = run.RuntimeSessionId,
        State = run.State,
        Outcome = run.Outcome,
        CleanupStatus = run.CleanupStatus,
        CleanupCompletedAt = run.CleanupCompletedAt,
        Version = run.Version,
        LeaseEpoch = run.LeaseEpoch,
        Deadline = run.Deadline,
        CreatedAt = run.CreatedAt,
        StartedAt = run.StartedAt,
        FinishedAt = run.FinishedAt,
        TerminationReason = run.TerminationReason,
        GraceExpiresAt = run.GraceExpiresAt,
        GitHubTokenCiphertext = run.GitHubCredential?.Ciphertext,
        GitHubTokenExpiresAt = run.GitHubCredential?.ExpiresAt,
        CreateIdempotencyKey = createIdempotencyKey,
    };
}
