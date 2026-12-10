using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.ControlPlane.AgentRuns;

/// <summary>
/// What a list row needs and nothing more: identity, lifecycle state, timing, and the fencing epoch.
/// It deliberately omits the credential metadata, workspace, runtime session, termination reason, and
/// grace bound an inspection carries — a list that repeated the whole run would make every row depend on
/// schema the list never reads. SPEC §12.3, ADR-0032.
/// </summary>
public sealed record AgentRunSummary(
    long RunId,
    long TaskId,
    long RequirementsRevision,
    string AgentId,
    string AttemptId,
    AgentRunState State,
    AgentRunOutcome? Outcome,
    CleanupStatus CleanupStatus,
    long Version,
    long LeaseEpoch,
    DateTimeOffset CreatedAt,
    DateTimeOffset Deadline,
    DateTimeOffset? StartedAt,
    DateTimeOffset? FinishedAt);
