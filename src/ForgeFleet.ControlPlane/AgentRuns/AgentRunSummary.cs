using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.ControlPlane.AgentRuns;

/// <summary>
/// What a list row needs and nothing more: identity, lifecycle state, timing, the fencing epoch, and
/// the live lease's liveness. The lease heartbeat is what lets a surface distinguish a run that is
/// merely waiting from one whose worker stopped heartbeating; no lease is not the same as a lapsed one.
/// It deliberately omits the credential metadata, workspace, runtime session, termination reason, and
/// grace bound an inspection carries — a list that repeated the whole run would make every row depend on
/// schema the list never reads. SPEC §12.3, §16.10, ADR-0032.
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
    DateTimeOffset? LeaseHeartbeatAt,
    DateTimeOffset? LeaseExpiresAt,
    DateTimeOffset CreatedAt,
    DateTimeOffset Deadline,
    DateTimeOffset? StartedAt,
    DateTimeOffset? FinishedAt);
