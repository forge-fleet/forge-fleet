using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.ControlPlane.AgentRuns;

/// <summary>
/// The body of a successful <c>POST /v1/agent-runs</c>. Every field is projected from the persisted
/// row, so the response reports stored state rather than echoing what the caller asked for.
/// SPEC §12.3.
/// </summary>
public sealed record AgentRunCreatedResponse(
    long RunId,
    long ProjectId,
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
    public static AgentRunCreatedResponse FromDomain(AgentRun run) => new(
        run.RunId,
        run.ProjectId,
        run.TaskId,
        run.AgentId,
        run.AttemptId,
        run.State,
        run.Outcome,
        run.CleanupStatus,
        run.Version,
        run.LeaseEpoch,
        run.Deadline,
        run.CreatedAt);
}
