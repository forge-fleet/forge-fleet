using System.ComponentModel.DataAnnotations.Schema;
using ForgeFleet.Contracts.Tasks;

namespace ForgeFleet.ControlPlane.Persistence;

/// <summary>
/// The persisted <c>Task</c> row from SPEC §10. The instruction and its revision live in
/// <see cref="TaskRevisionRecord"/>; this row holds only the task's identity, project binding, state, and
/// timing, so a new revision never mutates an existing row. SPEC §10, §11.1.
/// </summary>
public sealed class TaskRecord
{
    /// <summary>Database-assigned identity: a key this platform mints, so it is an integer. SPEC §10.</summary>
    [DatabaseGenerated(DatabaseGeneratedOption.Identity)]
    public long TaskId { get; set; }

    /// <summary>The project the task belongs to; every read is scoped by it. SPEC §10, ADR-0030.</summary>
    public long ProjectId { get; set; }

    /// <summary>A closed vocabulary (SPEC §11.1), so the column is a bounded string. SPEC §10.</summary>
    public TaskState State { get; set; } = TaskState.Proposed;

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
