using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.ControlPlane.AgentRuns;

/// <summary>
/// The inspection body from SPEC §12.3: lifecycle state, outcome, cleanup status, version,
/// deadline, and budget presence. It carries no budget counters — <see cref="HasBudget"/> only says
/// whether a ledger exists for the attempt — because the counters belong to the Gateway and a
/// second copy here would drift (ADR-0004).
/// </summary>
public sealed record AgentRunInspectionResponse(
    long RunId,
    long ProjectId,
    long TaskId,
    long RequirementsRevision,
    string RepositoryUrl,
    string Branch,
    string Instruction,
    string AgentId,
    string AttemptId,
    AgentRunState State,
    AgentRunOutcome? Outcome,
    CleanupStatus CleanupStatus,
    DateTimeOffset? CleanupCompletedAt,
    long Version,
    long LeaseEpoch,
    DateTimeOffset Deadline,
    DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? FinishedAt,
    bool HasBudget,
    DateTimeOffset? CredentialExpiresAt,
    int? CredentialRequestLimit,
    int? CredentialMaxConcurrentRequests,
    long? CredentialInputTokenLimit,
    long? CredentialOutputTokenLimit)
{
    /// <summary>
    /// <see cref="HasBudget"/> reflects whether the Control Plane has recorded a live credential
    /// expiry for the run. The Gateway remains the authority for budget counters; this response
    /// carries metadata only, not a second copy of its ledger. ADR-0004.
    /// </summary>
    public static AgentRunInspectionResponse FromDomain(AgentRun run) => new(
        run.RunId,
        run.ProjectId,
        run.TaskId,
        run.RequirementsRevision,
        run.RepositoryUrl,
        run.Branch,
        run.Instruction,
        run.AgentId,
        run.AttemptId,
        run.State,
        run.Outcome,
        run.CleanupStatus,
        run.CleanupCompletedAt,
        run.Version,
        run.LeaseEpoch,
        run.Deadline,
        run.CreatedAt,
        run.StartedAt,
        run.FinishedAt,
        HasBudget: run.Credential is not null,
        run.Credential?.ExpiresAt,
        run.Credential?.RequestLimit,
        run.Credential?.MaxConcurrentRequests,
        run.Credential?.InputTokenLimit,
        run.Credential?.OutputTokenLimit);
}
