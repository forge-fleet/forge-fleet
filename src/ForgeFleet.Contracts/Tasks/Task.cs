namespace ForgeFleet.Contracts.Tasks;

/// <summary>
/// A durable work item bound to a project: the instruction an operator handed the platform, versioned
/// before anything claims an agent for it. SPEC §10, §11.1.
/// </summary>
/// <remarks>
/// The type sits in <c>ForgeFleet.Contracts.Tasks</c> so it does not collide with
/// <see cref="System.Threading.Tasks.Task"/> for every file that imports <c>ForgeFleet.Contracts.Lifecycle</c>;
/// a host that needs both aliases this one (<c>using WorkTask = ForgeFleet.Contracts.Tasks.Task;</c>)
/// rather than qualifying every use.
/// <para>
/// <see cref="TaskId"/> is a database-generated identity because this platform mints it — unlike the
/// external <c>AttemptId</c> and <c>AgentId</c> strings (SPEC §10). <see cref="CurrentRevision"/> is the
/// highest revision persisted for the task; the revision rows themselves are the immutable history, so
/// a second revision replaces the first as current without mutating it and without changing the task's
/// state.
/// </para>
/// <para>
/// The state has a private setter and moves only through <see cref="TryTransition"/>, so the closed
/// table of SPEC §11.1 is consulted rather than restated by each writer.
/// </para>
/// </remarks>
public sealed class Task
{
    /// <summary>The value a task carries before the database assigns its identity.</summary>
    public const long UnassignedId = 0;

    public required long TaskId { get; init; }

    /// <summary>The project the task belongs to; every read is scoped by it. SPEC §10.</summary>
    public required long ProjectId { get; init; }

    /// <summary>The highest revision persisted for this task. SPEC §11.1.</summary>
    public required TaskRevision CurrentRevision { get; init; }

    public TaskState State { get; private set; } = TaskState.Proposed;

    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>
    /// A task that has just been accepted: <see cref="TaskState.Proposed"/> carrying its creator's
    /// revision, with nothing yet claiming an agent for it. SPEC §11.1.
    /// </summary>
    public static Task Create(
        long taskId,
        long projectId,
        TaskRevision revision,
        DateTimeOffset createdAt)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(taskId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(projectId);
        ArgumentNullException.ThrowIfNull(revision);

        if (revision.RequirementsRevision != TaskRevision.FirstRevision)
        {
            throw new ArgumentOutOfRangeException(
                nameof(revision),
                revision.RequirementsRevision,
                "A new task's first revision is numbered 1. SPEC §11.1.");
        }

        return new Task
        {
            TaskId = taskId,
            ProjectId = projectId,
            CurrentRevision = revision,
            CreatedAt = createdAt,
            UpdatedAt = createdAt,
        };
    }

    /// <summary>
    /// Rebuilds a task from persisted state. Only a store calls this; every other caller moves the task
    /// through <see cref="TryTransition"/> so the private setter stays writable solely through the state
    /// machine.
    /// </summary>
    public static Task Restore(
        long taskId,
        long projectId,
        TaskRevision currentRevision,
        TaskState state,
        DateTimeOffset createdAt,
        DateTimeOffset updatedAt) => new()
        {
            TaskId = taskId,
            ProjectId = projectId,
            CurrentRevision = currentRevision,
            State = state,
            CreatedAt = createdAt,
            UpdatedAt = updatedAt,
        };

    /// <summary>
    /// Applies a transition, rejecting an edge the closed table (SPEC §11.1) does not permit. Returns
    /// <see langword="false"/> rather than throwing so a caller can report the refusal as its own answer
    /// instead of turning a duplicate move into a crash.
    /// </summary>
    public bool TryTransition(TaskState to, DateTimeOffset now)
    {
        if (!TaskTransitions.CanTransition(State, to))
        {
            return false;
        }

        State = to;
        UpdatedAt = now;
        return true;
    }
}
