
namespace ForgeFleet.ControlPlane.Tasks;

/// <summary>
/// One page of a project's tasks, newest first. <see cref="NextTaskId"/> is the cursor to send as
/// <c>after</c> next, and <see cref="HasMore"/> says whether another page follows. The rows are
/// <see cref="TaskSummary"/> values and not whole tasks, so the read never loads the instruction a list never
/// returns. SPEC §12.3, ADR-0032.
/// </summary>
public sealed record TaskPage(
    IReadOnlyList<TaskSummary> Tasks,
    long? NextTaskId,
    bool HasMore);
