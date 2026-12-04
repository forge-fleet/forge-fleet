using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.ControlPlane.Persistence;

namespace ForgeFleet.ControlPlane.AgentRuns;

/// <summary>
/// The inspection body from SPEC §12.3: lifecycle state, outcome, cleanup status, version,
/// deadline, and budget presence. It carries no budget counters — <see cref="HasBudget"/> only says
/// whether a ledger exists for the attempt — because the counters belong to the Gateway and a
/// second copy here would drift (ADR-0004).
/// </summary>
public sealed record AgentRunInspectionResponse(
    string RunId,
    string TaskId,
    string AgentId,
    string AttemptId,
    AgentRunState State,
    AgentRunOutcome? Outcome,
    CleanupStatus CleanupStatus,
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
    /// <see cref="HasBudget"/> is always <see langword="false"/> today because no code attaches a
    /// budget ledger to a run. The Gateway's ledger (<c>llm_gateway.llm_grants</c>, keyed by
    /// <c>TokenHash</c> with <c>AttemptId</c> indexed) is reachable, so this is not an access
    /// limitation: presence should not be inferred from another service's table before anything
    /// writes it. When creation starts attaching a ledger this becomes a lookup. ADR-0020.
    /// </summary>
    public static AgentRunInspectionResponse FromRecord(AgentRunRecord record) => new(
        record.RunId,
        record.TaskId,
        record.AgentId,
        record.AttemptId,
        record.State,
        record.Outcome,
        record.CleanupStatus,
        record.Version,
        record.LeaseEpoch,
        record.Deadline,
        record.CreatedAt,
        record.StartedAt,
        record.FinishedAt,
        HasBudget: record.CredentialExpiresAt is not null,
        record.CredentialExpiresAt,
        record.CredentialRequestLimit,
        record.CredentialMaxConcurrentRequests,
        record.CredentialInputTokenLimit,
        record.CredentialOutputTokenLimit);
}
