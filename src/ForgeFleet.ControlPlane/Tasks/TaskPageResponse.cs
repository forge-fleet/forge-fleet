using ForgeFleet.Contracts.Tasks;
using WorkTask = ForgeFleet.Contracts.Tasks.Task;
namespace ForgeFleet.ControlPlane.Tasks;

/// <summary>
/// The body of a task-list page. <see cref="NextTaskId"/> is the cursor to pass as <c>after</c> next, and
/// <see cref="HasMore"/> says whether another page follows. An empty <see cref="Tasks"/> with
/// <see cref="HasMore"/> false is a project with nothing beyond the cursor, not an error. SPEC §12.3.
/// </summary>
public sealed record TaskPageResponse(
    long? NextTaskId,
    bool HasMore,
    IReadOnlyList<TaskResponse> Tasks);
