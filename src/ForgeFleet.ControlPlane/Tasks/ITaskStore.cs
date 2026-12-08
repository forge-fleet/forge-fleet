using ForgeFleet.ControlPlane.Audit;

using TaskState = ForgeFleet.Contracts.Tasks.TaskState;
using WorkTask = ForgeFleet.Contracts.Tasks.Task;
namespace ForgeFleet.ControlPlane.Tasks;

/// <summary>
/// The persistence boundary behind the task endpoints. An interface so an endpoint is testable against a
/// substitute without a database, while production uses PostgreSQL. SPEC §11.1, §12.3.
/// </summary>
public interface ITaskStore
{
    /// <summary>
    /// Persists a new task and its revision 1 in one transaction, or reports why it could not. The task
    /// starts <see cref="TaskState.Proposed"/>; the state is never taken from the caller. SPEC §11.1.
    /// </summary>
    /// <param name="allowance">
    /// The capability verdict the authorization pipeline reached for this request. It is staged into the
    /// same transaction as the task, so an allow that persists a change writes its audit row with the
    /// mutation and a failed insert leaves no row claiming it was permitted. LC-08, ADR-0034.
    /// </param>
    Task<WorkTask> CreateAsync(
        NewTask task,
        AuditAllowance allowance,
        CancellationToken cancellationToken);

    /// <summary>
    /// Appends a revision to an existing task in the caller's project and returns the task as it now
    /// reads. The number is the next one the store assigns, and revision 1 is left untouched: a revision
    /// is immutable and a new one is a new row. SPEC §11.1.
    /// </summary>
    /// <returns>
    /// The updated task, or <see langword="null"/> when the task does not exist in that project. The
    /// project is filtered in the query, so another project's task is one answer with an unknown id.
    /// SPEC §10, ADR-0030.
    /// </returns>
    /// <param name="allowance">
    /// The same verdict the create path carries: replacing a task's requirements is a change, so its allow
    /// is staged into the revision's transaction and committed with it. LC-08, ADR-0034.
    /// </param>
    Task<WorkTask?> AddRevisionAsync(
        NewTaskRevision revision,
        AuditAllowance allowance,
        CancellationToken cancellationToken);

    /// <summary>
    /// Moves a task through the closed table of SPEC §11.1. The store, not a caller, owns the legality
    /// check: an edge the table does not permit is refused here so no endpoint has to remember the table.
    /// </summary>
    /// <param name="projectId">The caller's project; a task in another project is <c>NotFound</c>.</param>
    Task<TaskTransitionResult> TransitionAsync(
        long taskId,
        long projectId,
        TaskState target,
        DateTimeOffset now,
        CancellationToken cancellationToken);

    /// <summary>
    /// The task as persisted, or <see langword="null"/> when no such task exists <em>in the caller's
    /// project</em>. The project is filtered in the query, so a task in another project is one answer with
    /// an unknown id: <c>404</c>, never <c>403</c>. SPEC §12.3, ADR-0030.
    /// </summary>
    Task<WorkTask?> FindAsync(
        long taskId,
        long projectId,
        CancellationToken cancellationToken);

    /// <summary>
    /// One page of the caller's project's tasks, newest first, keyset-paged on task id. SPEC §12.3,
    /// ADR-0032.
    /// </summary>
    Task<TaskPage> ListAsync(TaskListQuery query, CancellationToken cancellationToken);
}
