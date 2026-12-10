using ForgeFleet.Contracts.Tasks;
using ForgeFleet.ControlPlane.Persistence;
using Microsoft.EntityFrameworkCore;

namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// Seeds a task and its first requirements revision for tests that insert a run row directly. A run's
/// task id is now a composite foreign key to <c>task_revisions</c>, so a test that bypasses the task
/// endpoint still needs a real task row. SPEC §10, §11.1.
/// </summary>
internal static class TestTasks
{
    public const string RepositoryUrl = "https://github.com/acme/repo.git";
    public const string Branch = "main";
    public const string Instruction = "do the work";

    /// <summary>
    /// Seeds one Proposed task with <paramref name="revisions"/> consecutive requirements revisions. The
    /// identity column assigns the id, so the caller uses the returned value rather than assuming 1. Tests
    /// that insert several runs for one task ask for one revision per run, because a run is unique per
    /// revision. SPEC §10, §11.1, ADR-0030.
    /// </summary>
    public static async Task<long> SeedAsync(
        ControlPlaneDbContext db,
        long projectId,
        string instruction = Instruction,
        int revisions = 1)
    {
        var now = DateTimeOffset.UtcNow;
        var task = new TaskRecord
        {
            ProjectId = projectId,
            State = TaskState.Proposed,
            CreatedAt = now,
            UpdatedAt = now,
        };

        db.Tasks.Add(task);
        await db.SaveChangesAsync();

        db.TaskRevisions.Add(new TaskRevisionRecord
        {
            TaskId = task.TaskId,
            RequirementsRevision = Contracts.Tasks.TaskRevision.FirstRevision,
            Instruction = instruction,
            RepositoryUrl = RepositoryUrl,
            Branch = Branch,
            CreatedAt = now,
        });

        for (var revision = 2; revision <= revisions; revision++)
        {
            db.TaskRevisions.Add(new TaskRevisionRecord
            {
                TaskId = task.TaskId,
                RequirementsRevision = revision,
                Instruction = instruction,
                RepositoryUrl = RepositoryUrl,
                Branch = Branch,
                CreatedAt = now,
            });
        }

        await db.SaveChangesAsync();
        return task.TaskId;
    }
}
