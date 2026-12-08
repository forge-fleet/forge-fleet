
using TaskState = ForgeFleet.Contracts.Tasks.TaskState;
using WorkTask = ForgeFleet.Contracts.Tasks.Task;
namespace ForgeFleet.ControlPlane.Tasks;

/// <summary>
/// The outcome of asking the store to move a task through the SPEC §11.1 table: the task after the move,
/// a task that is not in the caller's project, or the edge the table refuses. A closed result so a caller
/// reads the task only when the move happened.
/// </summary>
public abstract record TaskTransitionResult
{
    private TaskTransitionResult()
    {
    }

    /// <summary>The move was permitted and persisted.</summary>
    public sealed record Transitioned(WorkTask Task) : TaskTransitionResult;

    /// <summary>No such task exists in the caller's project. SPEC §12.3, ADR-0030.</summary>
    public sealed record NotFound : TaskTransitionResult;

    /// <summary>
    /// The closed table of SPEC §11.1 does not permit this edge, so nothing was written. The refusal is
    /// the store's answer rather than a caller's <c>if</c>.
    /// </summary>
    public sealed record Refused(TaskState From, TaskState To) : TaskTransitionResult;
}
