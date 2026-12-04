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
    bool HasBudget)
{
    /// <summary>
    /// <see cref="HasBudget"/> is always <see langword="false"/> today: nothing attaches a ledger to
    /// a run, and the Gateway keys its ledger by attempt in another schema. A constant is the honest
    /// answer; guessing one would be worse. When creation starts attaching a ledger this becomes a
    /// lookup and the field begins to mean something.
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
        HasBudget: false);
}
