using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.ControlPlane.AgentRuns;

/// <summary>
/// One page request for <c>GET /v1/agent-runs</c>: the caller's project, the optional filters, and the
/// keyset cursor. <see cref="AfterRunId"/> is the last run id a previous page returned, so the next page
/// reads strictly older runs and a concurrently created run — which always receives a larger id — can
/// neither appear unexpectedly nor shift a row already paged over. SPEC §12.3, ADR-0032.
/// </summary>
/// <param name="ProjectId">The caller's project; the query filters on it, so another project's runs are unreachable.</param>
/// <param name="State">Only runs in this lifecycle state, when supplied.</param>
/// <param name="TaskId">Only runs for this task, when supplied.</param>
/// <param name="AttemptId">Only the run for this attempt, when supplied.</param>
/// <param name="AgentId">Only runs for this agent, when supplied.</param>
/// <param name="CreatedAfter">Only runs created strictly after this instant, when supplied.</param>
/// <param name="AfterRunId">The cursor: return runs with a smaller run id than this, when supplied.</param>
/// <param name="Max">The page bound, already clamped by the endpoint.</param>
public sealed record AgentRunListQuery(
    long ProjectId,
    AgentRunState? State,
    string? TaskId,
    string? AttemptId,
    string? AgentId,
    DateTimeOffset? CreatedAfter,
    long? AfterRunId,
    int Max);
