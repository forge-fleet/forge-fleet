
using WorkTask = ForgeFleet.Contracts.Tasks.Task;
namespace ForgeFleet.ControlPlane.Tasks;

/// <summary>
/// One page of a project's tasks, newest first. <see cref="NextTaskId"/> is the cursor to send as
/// <c>after</c> next, and <see cref="HasMore"/> says whether another page follows. The store returns
/// domain tasks, never the table row, so the endpoint depends on the projection rather than the schema.
/// SPEC §12.3, ADR-0032.
/// </summary>
public sealed record TaskPage(
    IReadOnlyList<WorkTask> Tasks,
    long? NextTaskId,
    bool HasMore);
