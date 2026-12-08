using ForgeFleet.ControlPlane.Persistence;
using ForgeFleet.ControlPlane.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using TaskRevision = ForgeFleet.Contracts.Tasks.TaskRevision;
using TaskState = ForgeFleet.Contracts.Tasks.TaskState;
using WorkTask = ForgeFleet.Contracts.Tasks.Task;

namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// Task persistence against real PostgreSQL, because the guarantees under test are the database's: the
/// composite primary key on <c>(TaskId, RequirementsRevision)</c> is what makes a revision immutable and
/// numbered, and the <c>(ProjectId, TaskId)</c> index is what makes the project-scoped list a range scan.
/// SPEC §10, §11.1, §20.1.
/// </summary>
public sealed class PostgresTaskStoreTests(PostgresFixture fixture)
    : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    private long _projectId;

    public async Task InitializeAsync()
    {
        await fixture.ResetAsync();
        await using var db = await fixture.CreateDbContextAsync();
        _projectId = await TestProjects.SeedAsync(db);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private Task<ControlPlaneDbContext> CreateDbContextAsync() => fixture.CreateDbContextAsync();

    private static readonly Audit.AuditAllowance Allowance = new("operator-1", Authorization.ControlPlaneCapabilities.Tasks);

    private async Task<WorkTask> CreateTaskAsync(PostgresTaskStore store, string instruction = "do the thing") =>
        await store.CreateAsync(
            new NewTask
            {
                ProjectId = _projectId,
                Instruction = instruction,
                RepositoryUrl = "https://example.test/repo",
                Branch = "main",
                CreatedAt = Now,
            },
            Allowance,
            CancellationToken.None);

    [Fact]
    public async Task Create_persists_the_task_in_Proposed_at_revision_1_and_writes_the_allow_with_it()
    {
        await using var db = await CreateDbContextAsync();
        var store = new PostgresTaskStore(db);

        var task = await CreateTaskAsync(store);

        Assert.Equal(TaskState.Proposed, task.State);
        Assert.Equal(TaskRevision.FirstRevision, task.CurrentRevision.RequirementsRevision);
        Assert.Equal("do the thing", task.CurrentRevision.Instruction);

        var revisionCount = await db.TaskRevisions.CountAsync(r => r.TaskId == task.TaskId);
        Assert.Equal(1, revisionCount);

        var allowed = await db.AuditEvents.SingleAsync(e =>
            e.ProjectId == _projectId
            && e.Capability == Authorization.ControlPlaneCapabilities.Tasks
            && e.Decision == ForgeFleet.Contracts.Audit.AuditDecision.Allowed);
        Assert.Equal(ForgeFleet.Contracts.Audit.AuditDecisionReason.CapabilityGranted, allowed.Reason);
    }

    [Fact]
    public async Task A_second_revision_is_a_new_row_and_does_not_mutate_revision_1()
    {
        await using var db = await CreateDbContextAsync();
        var store = new PostgresTaskStore(db);
        var created = await CreateTaskAsync(store, "original instruction");

        var revised = await store.AddRevisionAsync(
            new NewTaskRevision
            {
                TaskId = created.TaskId,
                ProjectId = _projectId,
                Instruction = "revised instruction",
                RepositoryUrl = "https://example.test/repo",
                Branch = "feature",
                CreatedAt = Now.AddHours(1),
            },
            Allowance,
            CancellationToken.None);

        Assert.NotNull(revised);
        Assert.Equal(2, revised.CurrentRevision.RequirementsRevision);
        Assert.Equal("revised instruction", revised.CurrentRevision.Instruction);

        // Revision 1 is unchanged: it is a separate row, not an updated one.
        await using var verify = await CreateDbContextAsync();
        var first = await verify.TaskRevisions.SingleAsync(r =>
            r.TaskId == created.TaskId && r.RequirementsRevision == 1);
        Assert.Equal("original instruction", first.Instruction);
        Assert.Equal("main", first.Branch);

        var count = await verify.TaskRevisions.CountAsync(r => r.TaskId == created.TaskId);
        Assert.Equal(2, count);
    }

    [Fact]
    public async Task Create_rolls_the_allow_back_with_the_task_when_the_revision_save_fails()
    {
        // The allow is staged in the same transaction as the task and its revision, so a forced failure of
        // the revision save must leave neither a task nor a row claiming the write was permitted. LC-08,
        // ADR-0034.
        await using var db = new ControlPlaneDbContext(fixture.BuildOptions(new FailingTaskRevisionSaveInterceptor()));
        var store = new PostgresTaskStore(db);

        await Assert.ThrowsAnyAsync<DbUpdateException>(() => CreateTaskAsync(store));

        await using var verify = await CreateDbContextAsync();
        Assert.Empty(await verify.Tasks.Where(t => t.ProjectId == _projectId).ToListAsync());
        Assert.Empty(await verify.AuditEvents.Where(e => e.ProjectId == _projectId).ToListAsync());
    }

    [Fact]
    public async Task A_revision_rolls_the_allow_back_with_it_when_its_save_fails()
    {
        await using var seed = await CreateDbContextAsync();
        var created = await CreateTaskAsync(new PostgresTaskStore(seed));

        await using var db = new ControlPlaneDbContext(fixture.BuildOptions(new FailingTaskRevisionSaveInterceptor()));
        var store = new PostgresTaskStore(db);

        await Assert.ThrowsAnyAsync<DbUpdateException>(() => store.AddRevisionAsync(
            new NewTaskRevision
            {
                TaskId = created.TaskId,
                ProjectId = _projectId,
                Instruction = "revised",
                RepositoryUrl = "https://example.test/repo",
                Branch = "feature",
                CreatedAt = Now.AddHours(1),
            },
            Allowance,
            CancellationToken.None));

        await using var verify = await CreateDbContextAsync();
        Assert.Single(await verify.TaskRevisions.Where(r => r.TaskId == created.TaskId).ToListAsync());
        // Only the create's allow: the refused revision left no row claiming it was permitted.
        Assert.Equal(1, await verify.AuditEvents.CountAsync(e =>
            e.ProjectId == _projectId && e.Decision == ForgeFleet.Contracts.Audit.AuditDecision.Allowed));
    }

    [Fact]
    public async Task Every_read_and_the_append_refuse_a_task_row_with_no_revision()
    {
        // Written past the store, because the store cannot produce this state: creation writes revision 1 in
        // the same transaction. A row that somehow lacks it is corrupt, and every path must agree rather
        // than answering 404 from one and inventing revision 1 from another. SPEC §11.1, §16.3.
        long taskId;
        await using (var seed = await CreateDbContextAsync())
        {
            var record = new TaskRecord
            {
                ProjectId = _projectId,
                State = TaskState.Proposed,
                CreatedAt = Now,
                UpdatedAt = Now,
            };
            seed.Tasks.Add(record);
            await seed.SaveChangesAsync();
            taskId = record.TaskId;
        }

        await using var db = await CreateDbContextAsync();
        var store = new PostgresTaskStore(db);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => store.FindAsync(taskId, _projectId, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => store.TransitionAsync(taskId, _projectId, TaskState.Ready, Now, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => store.ListAsync(new TaskListQuery(_projectId, AfterTaskId: null, Max: 10), CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => store.AddRevisionAsync(
                new NewTaskRevision
                {
                    TaskId = taskId,
                    ProjectId = _projectId,
                    Instruction = "would become revision 1",
                    RepositoryUrl = "https://example.test/repo",
                    Branch = "main",
                    CreatedAt = Now,
                },
                Allowance,
                CancellationToken.None));

        // Nothing was written by the append: the corrupt row still has no revision.
        await using var verify = await CreateDbContextAsync();
        Assert.Empty(await verify.TaskRevisions.Where(r => r.TaskId == taskId).ToListAsync());
    }

    [Fact]
    public async Task Find_is_scoped_to_the_project()
    {
        await using var db = await CreateDbContextAsync();
        var store = new PostgresTaskStore(db);
        var created = await CreateTaskAsync(store);

        await using var read = await CreateDbContextAsync();
        var reader = new PostgresTaskStore(read);

        Assert.NotNull(await reader.FindAsync(created.TaskId, _projectId, CancellationToken.None));
        Assert.Null(await reader.FindAsync(created.TaskId, _projectId + 1, CancellationToken.None));
    }

    [Fact]
    public async Task AddRevision_refuses_a_task_in_another_project()
    {
        await using var db = await CreateDbContextAsync();
        var store = new PostgresTaskStore(db);
        var created = await CreateTaskAsync(store);

        await using var write = await CreateDbContextAsync();
        var writer = new PostgresTaskStore(write);
        var result = await writer.AddRevisionAsync(
            new NewTaskRevision
            {
                TaskId = created.TaskId,
                ProjectId = _projectId + 1,
                Instruction = "foreign",
                RepositoryUrl = "https://example.test/repo",
                Branch = "main",
                CreatedAt = Now.AddHours(1),
            },
            Allowance,
            CancellationToken.None);

        Assert.Null(result);
    }

    [Fact]
    public async Task Transition_is_refused_by_the_store_for_an_edge_the_table_does_not_permit()
    {
        await using var db = await CreateDbContextAsync();
        var store = new PostgresTaskStore(db);
        var created = await CreateTaskAsync(store);

        await using var write = await CreateDbContextAsync();
        var writer = new PostgresTaskStore(write);

        // Proposed -> Done is not an edge of SPEC §11.1.
        var refused = await writer.TransitionAsync(
            created.TaskId, _projectId, TaskState.Done, Now.AddMinutes(1), CancellationToken.None);

        var refusal = Assert.IsType<TaskTransitionResult.Refused>(refused);
        Assert.Equal(TaskState.Proposed, refusal.From);
        Assert.Equal(TaskState.Done, refusal.To);

        // Nothing was written: the task is still Proposed.
        await using var verify = await CreateDbContextAsync();
        var stored = await verify.Tasks.SingleAsync(t => t.TaskId == created.TaskId);
        Assert.Equal(TaskState.Proposed, stored.State);
    }

    [Fact]
    public async Task Transition_persists_a_permitted_edge()
    {
        await using var db = await CreateDbContextAsync();
        var store = new PostgresTaskStore(db);
        var created = await CreateTaskAsync(store);

        await using var write = await CreateDbContextAsync();
        var writer = new PostgresTaskStore(write);

        var moved = await writer.TransitionAsync(
            created.TaskId, _projectId, TaskState.Ready, Now.AddMinutes(1), CancellationToken.None);

        Assert.IsType<TaskTransitionResult.Transitioned>(moved);

        await using var verify = await CreateDbContextAsync();
        var stored = await verify.Tasks.SingleAsync(t => t.TaskId == created.TaskId);
        Assert.Equal(TaskState.Ready, stored.State);
    }

    [Fact]
    public async Task Transition_reports_NotFound_for_another_projects_task()
    {
        await using var db = await CreateDbContextAsync();
        var store = new PostgresTaskStore(db);
        var created = await CreateTaskAsync(store);

        await using var write = await CreateDbContextAsync();
        var writer = new PostgresTaskStore(write);

        var result = await writer.TransitionAsync(
            created.TaskId, _projectId + 1, TaskState.Ready, Now.AddMinutes(1), CancellationToken.None);

        Assert.IsType<TaskTransitionResult.NotFound>(result);
    }

    [Fact]
    public async Task List_projects_each_tasks_current_revision_after_it_is_revised()
    {
        await using var db = await CreateDbContextAsync();
        var store = new PostgresTaskStore(db);

        var single = await CreateTaskAsync(store, "single revision");
        var revised = await CreateTaskAsync(store, "before revision");

        await using var write = await CreateDbContextAsync();
        var writer = new PostgresTaskStore(write);
        await writer.AddRevisionAsync(
            new NewTaskRevision
            {
                TaskId = revised.TaskId,
                ProjectId = _projectId,
                Instruction = "after revision",
                RepositoryUrl = "https://example.test/repo",
                Branch = "feature",
                CreatedAt = Now.AddHours(1),
            },
            Allowance,
            CancellationToken.None);

        await using var read = await CreateDbContextAsync();
        var reader = new PostgresTaskStore(read);
        var page = await reader.ListAsync(new TaskListQuery(_projectId, AfterTaskId: null, Max: 10), CancellationToken.None);

        // The list carries the highest revision of each task, not revision 1: a page that showed the
        // original instruction for a revised task would report requirements nobody is working to.
        var byId = page.Tasks.ToDictionary(t => t.TaskId, t => t.RequirementsRevision);
        Assert.Equal(2, byId[revised.TaskId]);
        Assert.Equal(1, byId[single.TaskId]);
    }

    [Fact]
    public async Task The_list_query_uses_the_project_task_index_and_does_not_scan_the_table()
    {
        await using (var seed = await CreateDbContextAsync())
        {
            // Created through the store rather than inserted, so each row has the revision 1 the list
            // projects; a task without one is corrupt and the store refuses to list it.
            var seeder = new PostgresTaskStore(seed);
            for (var i = 0; i < 60; i++)
            {
                await CreateTaskAsync(seeder, $"task {i}");
            }
        }

        var interceptor = new CapturingTaskQueryInterceptor();
        await using var db = new ControlPlaneDbContext(fixture.BuildOptions(interceptor));
        var store = new PostgresTaskStore(db);

        var page = await store.ListAsync(new TaskListQuery(_projectId, AfterTaskId: null, Max: 50), CancellationToken.None);
        Assert.Equal(50, page.Tasks.Count);

        // The page query, not the revision lookup that follows it: the interceptor records both.
        Assert.NotNull(interceptor.TaskListSql);

        // Explain the exact SQL the list sent, with its own parameters, so the plan is the one paging would
        // get. A sequential scan is the failure this guards against: the composite index exists precisely so
        // paging neither sorts nor scans. SPEC §12.3, ADR-0032.
        var plan = await ExplainAsync(interceptor.TaskListSql, interceptor.TaskListParameters);

        Assert.Contains("IX_tasks_ProjectId_TaskId", plan, StringComparison.Ordinal);
        Assert.DoesNotContain("Seq Scan on tasks", plan, StringComparison.Ordinal);
    }

    /// <summary>
    /// Records the command that selects from <c>control_plane.tasks</c>, ignoring the revision lookup
    /// <see cref="PostgresTaskStore.ListAsync"/> runs after it, so the explained SQL is the page query.
    /// </summary>
    private sealed class CapturingTaskQueryInterceptor : DbCommandInterceptor
    {
        public string? TaskListSql { get; private set; }

        public IReadOnlyList<System.Data.Common.DbParameter> TaskListParameters { get; private set; } = [];

        public string? TaskListRevisionSql { get; private set; }

        public override InterceptionResult<System.Data.Common.DbDataReader> ReaderExecuting(
            System.Data.Common.DbCommand command,
            CommandEventData eventData,
            InterceptionResult<System.Data.Common.DbDataReader> result)
        {
            Capture(command);
            return result;
        }

        public override ValueTask<InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command,
            CommandEventData eventData,
            InterceptionResult<System.Data.Common.DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Capture(command);
            return ValueTask.FromResult(result);
        }

        private void Capture(System.Data.Common.DbCommand command)
        {
            if (command.CommandText.Contains("task_revisions", StringComparison.Ordinal))
            {
                TaskListRevisionSql = command.CommandText;
                return;
            }

            if (command.CommandText.Contains("FROM control_plane.tasks", StringComparison.Ordinal))
            {
                TaskListSql = command.CommandText;
                TaskListParameters = [.. command.Parameters.Cast<System.Data.Common.DbParameter>()];
            }
        }
    }

    [Fact]
    public async Task The_list_read_does_not_select_the_instruction_column()
    {
        await using var seed = await CreateDbContextAsync();
        var seeder = new PostgresTaskStore(seed);
        await CreateTaskAsync(seeder, "an instruction that must not be read by a list");

        var interceptor = new CapturingTaskQueryInterceptor();
        await using var db = new ControlPlaneDbContext(fixture.BuildOptions(interceptor));
        var store = new PostgresTaskStore(db);

        await store.ListAsync(new TaskListQuery(_projectId, AfterTaskId: null, Max: 10), CancellationToken.None);

        Assert.NotNull(interceptor.TaskListRevisionSql);
        // The revision subquery projects the number, not the row: a list that selected the entity would
        // move up to 20,000 characters per task for text the response never carries. SPEC §12.3.
        Assert.DoesNotContain("\"Instruction\"", interceptor.TaskListRevisionSql, StringComparison.Ordinal);
        Assert.Contains("max(", interceptor.TaskListRevisionSql, StringComparison.OrdinalIgnoreCase);
    }

    private async Task<string> ExplainAsync(string sql, IReadOnlyList<System.Data.Common.DbParameter> parameters)
    {
        await using var connection = new Npgsql.NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();

        await using var command = connection.CreateCommand();
        command.CommandText = $"EXPLAIN (ANALYZE, BUFFERS, FORMAT TEXT) {sql}";
        foreach (var parameter in parameters)
        {
            // A captured parameter belongs to a disposed command; clone it onto this one by value.
            var clone = command.CreateParameter();
            clone.ParameterName = parameter.ParameterName;
            clone.Value = parameter.Value;
            clone.DbType = parameter.DbType;
            command.Parameters.Add(clone);
        }

        var lines = new System.Text.StringBuilder();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            lines.AppendLine(reader.GetString(0));
        }

        return lines.ToString();
    }

    [Fact]
    public async Task List_is_cursor_paged_newest_first_and_project_scoped()
    {
        await using var db = await CreateDbContextAsync();
        var store = new PostgresTaskStore(db);

        var first = await CreateTaskAsync(store, "first");
        var second = await CreateTaskAsync(store, "second");
        var third = await CreateTaskAsync(store, "third");

        await using var read = await CreateDbContextAsync();
        var reader = new PostgresTaskStore(read);

        var page1 = await reader.ListAsync(new TaskListQuery(_projectId, AfterTaskId: null, Max: 2), CancellationToken.None);
        Assert.Equal(2, page1.Tasks.Count);
        Assert.True(page1.HasMore);
        Assert.Equal(third.TaskId, page1.Tasks[0].TaskId);
        Assert.Equal(second.TaskId, page1.Tasks[1].TaskId);
        Assert.Equal(second.TaskId, page1.NextTaskId);

        var page2 = await reader.ListAsync(new TaskListQuery(_projectId, page1.NextTaskId, Max: 2), CancellationToken.None);
        Assert.Single(page2.Tasks);
        Assert.Equal(first.TaskId, page2.Tasks[0].TaskId);
        Assert.False(page2.HasMore);

        // Another project sees none of them.
        var foreign = await reader.ListAsync(new TaskListQuery(_projectId + 1, AfterTaskId: null, Max: 10), CancellationToken.None);
        Assert.Empty(foreign.Tasks);
    }
}
