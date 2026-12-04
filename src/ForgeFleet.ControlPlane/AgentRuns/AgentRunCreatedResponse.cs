using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.ControlPlane.Persistence;

namespace ForgeFleet.ControlPlane.AgentRuns;

/// <summary>
/// The body of a successful <c>POST /v1/agent-runs</c>. Every field is projected from the persisted
/// row, so the response reports stored state rather than echoing what the caller asked for.
/// SPEC §12.3.
/// </summary>
public sealed record AgentRunCreatedResponse(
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
    DateTimeOffset CreatedAt)
{
    public static AgentRunCreatedResponse FromRecord(AgentRunRecord record) => new(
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
        record.CreatedAt);
}
