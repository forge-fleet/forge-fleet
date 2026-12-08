using ForgeFleet.Contracts.Tasks;
using WorkTask = ForgeFleet.Contracts.Tasks.Task;
namespace ForgeFleet.ControlPlane.Tasks;

/// <summary>
/// One page request for <c>GET /v1/projects/{projectId}/tasks</c>: the caller's project and the keyset
/// cursor. <see cref="AfterTaskId"/> is the last task id a previous page returned, so the next page reads
/// strictly older tasks and a concurrently created task — which always receives a larger id — can neither
/// appear unexpectedly nor shift a row already paged over. SPEC §12.3, ADR-0032.
/// </summary>
/// <param name="ProjectId">The caller's project; the query filters on it, so another project's tasks are unreachable.</param>
/// <param name="AfterTaskId">The cursor: return tasks with a smaller id than this, when supplied.</param>
/// <param name="Max">The page bound, already clamped by the endpoint.</param>
public sealed record TaskListQuery(
    long ProjectId,
    long? AfterTaskId,
    int Max);
