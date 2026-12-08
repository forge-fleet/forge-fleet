using TaskRevision = ForgeFleet.Contracts.Tasks.TaskRevision;
using TaskState = ForgeFleet.Contracts.Tasks.TaskState;
using TaskTransitions = ForgeFleet.Contracts.Tasks.TaskTransitions;
using WorkTask = ForgeFleet.Contracts.Tasks.Task;

namespace ForgeFleet.Contracts.Tests;

/// <summary>
/// The task state machine of SPEC §11.1. Every row the table defines is exercised, plus the edges it
/// does not, because the store's legality check is only as good as this table.
/// </summary>
public sealed class TaskTransitionTests
{
    [Theory]
    // Proposed -> Ready -> Running -> Review -> Done
    [InlineData(TaskState.Proposed, TaskState.Ready, true)]
    [InlineData(TaskState.Ready, TaskState.Running, true)]
    [InlineData(TaskState.Running, TaskState.Review, true)]
    [InlineData(TaskState.Review, TaskState.Done, true)]
    // Review -> Ready (rework after review)
    [InlineData(TaskState.Review, TaskState.Ready, true)]
    // Proposed | Ready | Running -> Cancelled | Superseded
    [InlineData(TaskState.Proposed, TaskState.Cancelled, true)]
    [InlineData(TaskState.Proposed, TaskState.Superseded, true)]
    [InlineData(TaskState.Ready, TaskState.Cancelled, true)]
    [InlineData(TaskState.Ready, TaskState.Superseded, true)]
    [InlineData(TaskState.Running, TaskState.Cancelled, true)]
    [InlineData(TaskState.Running, TaskState.Superseded, true)]
    // A terminal task accepts nothing.
    [InlineData(TaskState.Done, TaskState.Ready, false)]
    [InlineData(TaskState.Done, TaskState.Running, false)]
    [InlineData(TaskState.Cancelled, TaskState.Ready, false)]
    [InlineData(TaskState.Superseded, TaskState.Proposed, false)]
    // Edges the table never defines are refused, not inferred.
    [InlineData(TaskState.Proposed, TaskState.Running, false)]
    [InlineData(TaskState.Proposed, TaskState.Done, false)]
    [InlineData(TaskState.Ready, TaskState.Review, false)]
    [InlineData(TaskState.Running, TaskState.Done, false)]
    [InlineData(TaskState.Review, TaskState.Cancelled, false)]
    [InlineData(TaskState.Review, TaskState.Superseded, false)]
    public void CanTransition_matches_the_closed_table(TaskState from, TaskState to, bool expected) =>
        Assert.Equal(expected, TaskTransitions.CanTransition(from, to));

    [Theory]
    [InlineData(TaskState.Done, true)]
    [InlineData(TaskState.Cancelled, true)]
    [InlineData(TaskState.Superseded, true)]
    [InlineData(TaskState.Proposed, false)]
    [InlineData(TaskState.Ready, false)]
    [InlineData(TaskState.Running, false)]
    [InlineData(TaskState.Review, false)]
    public void IsTerminal_names_exactly_the_three_closed_states(TaskState state, bool expected) =>
        Assert.Equal(expected, TaskTransitions.IsTerminal(state));

    [Theory]
    [InlineData(TaskState.Proposed, TaskState.Ready, TaskState.Cancelled, TaskState.Superseded)]
    [InlineData(TaskState.Ready, TaskState.Running, TaskState.Cancelled, TaskState.Superseded)]
    [InlineData(TaskState.Running, TaskState.Review, TaskState.Cancelled, TaskState.Superseded)]
    [InlineData(TaskState.Review, TaskState.Done, TaskState.Ready)]
    public void AllowedFrom_is_the_table_row_for_the_state(TaskState from, params TaskState[] expected) =>
        Assert.Equal(expected.ToHashSet(), TaskTransitions.AllowedFrom(from).ToHashSet());

    [Theory]
    [InlineData(TaskState.Done)]
    [InlineData(TaskState.Cancelled)]
    [InlineData(TaskState.Superseded)]
    public void AllowedFrom_a_terminal_state_is_empty(TaskState terminal) =>
        Assert.Empty(TaskTransitions.AllowedFrom(terminal));

    [Fact]
    public void A_new_task_is_proposed_at_revision_one()
    {
        var now = DateTimeOffset.UnixEpoch;
        var revision = new TaskRevision(0, TaskRevision.FirstRevision, "do the thing", "https://example.test/repo", "main", now);

        var task = WorkTask.Create(0, 7, revision, now);

        Assert.Equal(TaskState.Proposed, task.State);
        Assert.Equal(1, task.CurrentRevision.RequirementsRevision);
    }

    [Fact]
    public void Create_refuses_a_first_revision_that_is_not_numbered_one()
    {
        var now = DateTimeOffset.UnixEpoch;
        var revision = new TaskRevision(0, 2, "do the thing", "https://example.test/repo", "main", now);

        Assert.Throws<ArgumentOutOfRangeException>(() => WorkTask.Create(0, 7, revision, now));
    }

    [Fact]
    public void TryTransition_refuses_an_edge_the_table_does_not_permit_and_leaves_the_task_unchanged()
    {
        var now = DateTimeOffset.UnixEpoch;
        var revision = new TaskRevision(1, TaskRevision.FirstRevision, "x", "https://example.test/repo", "main", now);
        var task = WorkTask.Restore(1, 7, revision, TaskState.Proposed, now, now);

        Assert.False(task.TryTransition(TaskState.Done, now.AddMinutes(1)));
        Assert.Equal(TaskState.Proposed, task.State);
    }

    [Fact]
    public void A_permitted_transition_moves_the_state_and_stamps_the_update()
    {
        var now = DateTimeOffset.UnixEpoch;
        var revision = new TaskRevision(1, TaskRevision.FirstRevision, "x", "https://example.test/repo", "main", now);
        var task = WorkTask.Restore(1, 7, revision, TaskState.Proposed, now, now);

        Assert.True(task.TryTransition(TaskState.Ready, now.AddMinutes(1)));
        Assert.Equal(TaskState.Ready, task.State);
        Assert.Equal(now.AddMinutes(1), task.UpdatedAt);
    }
}
