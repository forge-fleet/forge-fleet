using System.Collections.Frozen;

namespace ForgeFleet.Contracts.Tasks;

/// <summary>
/// The permitted edges of the task state machine (SPEC §11.1). Kept in Contracts so the Control Plane
/// and whatever later drives a task through its states cannot disagree about what is legal, and so the
/// legality check is one table rather than an <c>if</c> in each writer.
/// </summary>
public static class TaskTransitions
{
    private static readonly FrozenDictionary<TaskState, FrozenSet<TaskState>> Allowed =
        new Dictionary<TaskState, TaskState[]>
        {
            [TaskState.Proposed] =
            [
                TaskState.Ready,
                TaskState.Cancelled,
                TaskState.Superseded,
            ],
            [TaskState.Ready] =
            [
                TaskState.Running,
                TaskState.Cancelled,
                TaskState.Superseded,
            ],
            [TaskState.Running] =
            [
                TaskState.Review,
                TaskState.Cancelled,
                TaskState.Superseded,
            ],
            // Rework after review returns the task to the queue rather than to Running: a new attempt is
            // claimed from Ready, exactly as the first one was. SPEC §11.1.
            [TaskState.Review] = [TaskState.Done, TaskState.Ready],
            [TaskState.Done] = [],
            [TaskState.Cancelled] = [],
            [TaskState.Superseded] = [],
        }.ToFrozenDictionary(kvp => kvp.Key, kvp => kvp.Value.ToFrozenSet());

    public static bool CanTransition(TaskState from, TaskState to) =>
        Allowed.TryGetValue(from, out var targets) && targets.Contains(to);

    public static IReadOnlySet<TaskState> AllowedFrom(TaskState from) =>
        Allowed.TryGetValue(from, out var targets) ? targets : FrozenSet<TaskState>.Empty;

    /// <summary>A task in a terminal state accepts no further transition. SPEC §11.1.</summary>
    public static bool IsTerminal(this TaskState state) => state is
        TaskState.Done or TaskState.Cancelled or TaskState.Superseded;
}
