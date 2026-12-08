namespace ForgeFleet.Contracts.Tasks;

/// <summary>
/// Lifecycle state of a task, the work item a run executes. SPEC §11.1.
/// </summary>
/// <remarks>
/// The state is a closed vocabulary in code rather than a lookup table, so a writer cannot insert a
/// value outside the set and a reader can switch exhaustively (SPEC §10, §27).
/// </remarks>
public enum TaskState
{
    /// <summary>The creator's revision exists and nothing has claimed an agent for it yet. SPEC §11.1.</summary>
    Proposed,

    /// <summary>The requirements are approved and the task may be scheduled. SPEC §11.1.</summary>
    Ready,

    /// <summary>An attempt is executing the task. SPEC §11.1.</summary>
    Running,

    /// <summary>Work is complete and awaiting review. SPEC §11.1.</summary>
    Review,

    /// <summary>The task's work is accepted. Terminal. SPEC §11.1.</summary>
    Done,

    /// <summary>An authorized actor cancelled the task. Terminal. SPEC §11.1.</summary>
    Cancelled,

    /// <summary>
    /// A different work item replaced this task before completion. Terminal, and distinct from
    /// <see cref="Cancelled"/> because the work is replaced rather than unwanted. An ordinary revision
    /// append is not supersession: the task keeps its identity and state across revisions. SPEC §11.1.
    /// </summary>
    Superseded,
}
