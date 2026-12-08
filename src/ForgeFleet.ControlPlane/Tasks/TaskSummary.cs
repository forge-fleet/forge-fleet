using TaskState = ForgeFleet.Contracts.Tasks.TaskState;

namespace ForgeFleet.ControlPlane.Tasks;

/// <summary>
/// What a task list row needs and nothing more: identity, lifecycle state, the current revision number, and
/// timing. It deliberately omits the instruction, repository URL, and branch — a page of up to
/// <see cref="TaskListEndpoints.MaxPageSize"/> full instructions would be megabytes for text an operator
/// reads one task at a time, and an inspection is where that content belongs. SPEC §12.3, ADR-0032.
/// </summary>
public sealed record TaskSummary(
    long TaskId,
    long ProjectId,
    TaskState State,
    long RequirementsRevision,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);
