
using TaskState = ForgeFleet.Contracts.Tasks.TaskState;
using WorkTask = ForgeFleet.Contracts.Tasks.Task;
namespace ForgeFleet.ControlPlane.Tasks;

/// <summary>
/// The body of a task read or creation, projected from the persisted task and its current revision. It
/// reports the state and the revision number the server assigned, so a client sees that a created task
/// starts <see cref="TaskState.Proposed"/> at revision 1 rather than assuming it. SPEC §11.1, §12.3.
/// </summary>
public sealed record TaskResponse(
    long TaskId,
    long ProjectId,
    TaskState State,
    long RequirementsRevision,
    string Instruction,
    string RepositoryUrl,
    string Branch,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt)
{
    public static TaskResponse FromDomain(WorkTask task) => new(
        task.TaskId,
        task.ProjectId,
        task.State,
        task.CurrentRevision.RequirementsRevision,
        task.CurrentRevision.Instruction,
        task.CurrentRevision.RepositoryUrl,
        task.CurrentRevision.Branch,
        task.CreatedAt,
        task.UpdatedAt);
}
