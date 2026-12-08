using ForgeFleet.ControlPlane.Audit;
using ForgeFleet.ControlPlane.Persistence;
using Microsoft.EntityFrameworkCore;
using TaskRevision = ForgeFleet.Contracts.Tasks.TaskRevision;
using TaskState = ForgeFleet.Contracts.Tasks.TaskState;
using WorkTask = ForgeFleet.Contracts.Tasks.Task;
namespace ForgeFleet.ControlPlane.Tasks;

/// <summary>
/// Tasks in PostgreSQL. A task and each of its revisions are rows, so a revision is immutable by
/// construction and the current revision is the highest number persisted for the task. Nothing is cached
/// in process, so two instances behind a load balancer reach the same answer (ADR-0011). SPEC §10, §11.1.
/// </summary>
/// <remarks>
/// The store owns the state machine, not the endpoint: a transition is judged by
/// <see cref="ForgeFleet.Contracts.Tasks.Task.TryTransition"/> inside the transaction that writes it, so
/// no caller can persist an edge SPEC §11.1 does not permit by forgetting an <c>if</c>.
/// </remarks>
public sealed class PostgresTaskStore(ControlPlaneDbContext db) : ITaskStore
{
    public async Task<WorkTask> CreateAsync(
        NewTask task,
        AuditAllowance allowance,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(allowance);

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        var revision = new TaskRevision(
            WorkTask.UnassignedId,
            TaskRevision.FirstRevision,
            task.Instruction,
            task.RepositoryUrl,
            task.Branch,
            task.CreatedAt);

        var domain = WorkTask.Create(WorkTask.UnassignedId, task.ProjectId, revision, task.CreatedAt);

        var record = new TaskRecord
        {
            ProjectId = domain.ProjectId,
            State = domain.State,
            CreatedAt = domain.CreatedAt,
            UpdatedAt = domain.UpdatedAt,
        };

        db.Tasks.Add(record);
        // The id is the database's to assign. Save the task first so the identity column has filled
        // TaskId, then write its revision against the real id rather than EF's pre-insert placeholder.
        await db.SaveChangesAsync(cancellationToken);

        db.TaskRevisions.Add(new TaskRevisionRecord
        {
            TaskId = record.TaskId,
            RequirementsRevision = TaskRevision.FirstRevision,
            Instruction = revision.Instruction,
            RepositoryUrl = revision.RepositoryUrl,
            Branch = revision.Branch,
            CreatedAt = revision.CreatedAt,
        });

        // The allow is committed with the task it authorized, in this same transaction: a save that fails
        // rolls the audit row back with the task, so an attempted change that never landed leaves no row
        // claiming it was permitted. LC-08, ADR-0023, ADR-0034.
        AuditLog.Stage(db, new NewAuditEvent
        {
            ProjectId = domain.ProjectId,
            ActorId = allowance.ActorId,
            Capability = allowance.Capability,
            Decision = ForgeFleet.Contracts.Audit.AuditDecision.Allowed,
            Target = ForgeFleet.Contracts.Audit.AuditTarget.None,
            Reason = ForgeFleet.Contracts.Audit.AuditDecisionReason.CapabilityGranted,
            OccurredAt = task.CreatedAt,
        });

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        var stored = WorkTask.Restore(
            record.TaskId,
            record.ProjectId,
            revision with { TaskId = record.TaskId },
            record.State,
            record.CreatedAt,
            record.UpdatedAt);

        return stored;
    }

    public async Task<WorkTask?> AddRevisionAsync(
        NewTaskRevision revision,
        AuditAllowance allowance,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(revision);
        ArgumentNullException.ThrowIfNull(allowance);

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        var taskRecord = await RowLocks.LockTaskAsync(db, revision.TaskId, cancellationToken);
        if (taskRecord is null || taskRecord.ProjectId != revision.ProjectId)
        {
            return null;
        }

        // A revision is a new row at the next number, never an update. Reading the maximum under the task
        // row lock keeps two concurrent revisions from agreeing on the same number; the composite primary
        // key is what refuses the loser rather than letting it overwrite.
        var highest = await db.TaskRevisions
            .Where(r => r.TaskId == revision.TaskId)
            .Select(r => (long?)r.RequirementsRevision)
            .MaxAsync(cancellationToken);

        // A task with no history is the corrupt row the other reads refuse, not a task at revision 0.
        // Treating it as zero would write the caller's instruction as revision 1 and destroy the evidence
        // that the original requirements existed, which is the opposite of what an append-only history is
        // for. SPEC §11.1.
        if (highest is null)
        {
            throw CorruptTask(revision.TaskId);
        }

        var next = highest.Value + 1;

        db.TaskRevisions.Add(new TaskRevisionRecord
        {
            TaskId = revision.TaskId,
            RequirementsRevision = next,
            Instruction = revision.Instruction,
            RepositoryUrl = revision.RepositoryUrl,
            Branch = revision.Branch,
            CreatedAt = revision.CreatedAt,
        });

        taskRecord.UpdatedAt = revision.CreatedAt;

        // The allow joins the revision in one commit: a failed insert rolls the audit row back with it,
        // so an attempted change that never landed leaves no row claiming it was permitted. LC-08.
        AuditLog.Stage(db, new NewAuditEvent
        {
            ProjectId = revision.ProjectId,
            ActorId = allowance.ActorId,
            Capability = allowance.Capability,
            Decision = ForgeFleet.Contracts.Audit.AuditDecision.Allowed,
            Target = ForgeFleet.Contracts.Audit.AuditTarget.None,
            Reason = ForgeFleet.Contracts.Audit.AuditDecisionReason.CapabilityGranted,
            OccurredAt = revision.CreatedAt,
        });

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return WorkTask.Restore(
            taskRecord.TaskId,
            taskRecord.ProjectId,
            new TaskRevision(
                revision.TaskId,
                next,
                revision.Instruction,
                revision.RepositoryUrl,
                revision.Branch,
                revision.CreatedAt),
            taskRecord.State,
            taskRecord.CreatedAt,
            taskRecord.UpdatedAt);
    }

    public async Task<TaskTransitionResult> TransitionAsync(
        long taskId,
        long projectId,
        TaskState target,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        var taskRecord = await RowLocks.LockTaskAsync(db, taskId, cancellationToken);
        if (taskRecord is null || taskRecord.ProjectId != projectId)
        {
            return new TaskTransitionResult.NotFound();
        }

        var current = await LoadCurrentRevisionAsync(taskId, cancellationToken);
        if (current is null)
        {
            // Creation writes revision 1 in the same transaction, so a row without one is corrupt.
            throw CorruptTask(taskId);
        }

        // The move is composed through the domain gate rather than re-derived here, exactly as
        // CommandDelivery.TryAdvance is: the store must not restate the closed table, and the decision is
        // taken against the row as it stands inside the lock so a concurrent move cannot be judged against
        // a state that has since changed. SPEC §11.1, ADR-0022.
        var task = WorkTask.Restore(
            taskRecord.TaskId,
            taskRecord.ProjectId,
            current,
            taskRecord.State,
            taskRecord.CreatedAt,
            taskRecord.UpdatedAt);

        var from = task.State;
        if (!task.TryTransition(target, now))
        {
            return new TaskTransitionResult.Refused(from, target);
        }

        taskRecord.State = task.State;
        taskRecord.UpdatedAt = task.UpdatedAt;

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return new TaskTransitionResult.Transitioned(WorkTask.Restore(
            taskRecord.TaskId,
            taskRecord.ProjectId,
            current,
            task.State,
            taskRecord.CreatedAt,
            taskRecord.UpdatedAt));
    }

    /// <summary>
    /// Scoped in SQL: the project predicate is part of the lookup, so a task owned by another project is
    /// indistinguishable from one that does not exist. SPEC §12.3, ADR-0030.
    /// </summary>
    public async Task<WorkTask?> FindAsync(
        long taskId,
        long projectId,
        CancellationToken cancellationToken)
    {
        var record = await db.Tasks
            .AsNoTracking()
            .FirstOrDefaultAsync(t => t.TaskId == taskId && t.ProjectId == projectId, cancellationToken);

        if (record is null)
        {
            return null;
        }

        var current = await LoadCurrentRevisionAsync(taskId, cancellationToken);
        if (current is null)
        {
            // A task row without a revision is corrupt, and it is corrupt in every read: returning null
            // here would answer 404 for a row that exists, which is the silent substitution SPEC §16.3
            // forbids and tells the caller the wrong thing. The same state fails loudly everywhere.
            throw CorruptTask(taskId);
        }

        return WorkTask.Restore(
            record.TaskId,
            record.ProjectId,
            current,
            record.State,
            record.CreatedAt,
            record.UpdatedAt);
    }

    private static InvalidOperationException CorruptTask(long taskId) =>
        new($"Task '{taskId}' has no requirements revision.");

    /// <summary>
    /// Keyset-paged, project-scoped list, newest first. The predicate and the ordering are the composite
    /// <c>(ProjectId, TaskId)</c> index, so a page is a range scan with no in-memory sort. SPEC §12.3,
    /// ADR-0032.
    /// </summary>
    public async Task<TaskPage> ListAsync(TaskListQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentOutOfRangeException.ThrowIfLessThan(query.Max, 1);

        var tasks = db.Tasks.AsNoTracking().Where(t => t.ProjectId == query.ProjectId);

        // The cursor is exclusive on task id: a page resumes strictly older than the last row handed back,
        // so a concurrently created task — always newer — cannot shift or repeat a row.
        if (query.AfterTaskId is { } afterTaskId)
        {
            tasks = tasks.Where(t => t.TaskId < afterTaskId);
        }

        // One extra row distinguishes "the page was full" from "that was everything".
        var rows = await tasks
            .OrderByDescending(t => t.TaskId)
            .Take(query.Max + 1)
            .ToListAsync(cancellationToken);

        var hasMore = rows.Count > query.Max;
        if (hasMore)
        {
            rows.RemoveAt(rows.Count - 1);
        }

        var ids = rows.ConvertAll(r => r.TaskId);

        // One query for the current revision number of every task on the page rather than one per row: the
        // page bound is the caller's, and a per-row read would make the list cost grow with it. Selecting
        // only the number is deliberate — the instruction is the largest column in the schema, and a page of
        // it is text this read never returns. SPEC §12.3, ADR-0032.
        var revisions = ids.Count == 0
            ? []
            : await db.TaskRevisions
                .AsNoTracking()
                .Where(r => ids.Contains(r.TaskId))
                .GroupBy(r => r.TaskId)
                .Select(g => new
                {
                    TaskId = g.Key,
                    RequirementsRevision = g.Max(r => r.RequirementsRevision),
                })
                .ToListAsync(cancellationToken);

        var byTask = revisions.ToDictionary(r => r.TaskId, r => r.RequirementsRevision);

        var page = new List<TaskSummary>(rows.Count);
        foreach (var row in rows)
        {
            // Every listed task has revision 1 by construction; a row with none is corrupt rather than a
            // task to skip, so it fails loudly instead of vanishing from the list.
            if (!byTask.TryGetValue(row.TaskId, out var revision))
            {
                throw CorruptTask(row.TaskId);
            }

            page.Add(new TaskSummary(
                row.TaskId,
                row.ProjectId,
                row.State,
                revision,
                row.CreatedAt,
                row.UpdatedAt));
        }

        var nextTaskId = page.Count > 0 ? page[^1].TaskId : query.AfterTaskId;
        return new TaskPage(page, nextTaskId, hasMore);
    }

    private async Task<TaskRevision?> LoadCurrentRevisionAsync(long taskId, CancellationToken cancellationToken)
    {
        var record = await db.TaskRevisions
            .AsNoTracking()
            .Where(r => r.TaskId == taskId)
            .OrderByDescending(r => r.RequirementsRevision)
            .FirstOrDefaultAsync(cancellationToken);

        return record is null ? null : ToRevision(record);
    }

    private static TaskRevision ToRevision(TaskRevisionRecord record) => new(
        record.TaskId,
        record.RequirementsRevision,
        record.Instruction,
        record.RepositoryUrl,
        record.Branch,
        record.CreatedAt);
}
