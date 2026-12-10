using ForgeFleet.Contracts.Events;
using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.ControlPlane.AgentRuns;
using ForgeFleet.ControlPlane.Events;
using ForgeFleet.ControlPlane.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// Exercises the event log against real PostgreSQL, because the guarantee under test is the
/// database's: the unique index on <c>(RunId, Sequence)</c> is what serializes two writers of one
/// run's stream. SPEC §10, §16.11, ADR-0023.
/// </summary>
public sealed class PostgresAgentEventStoreTests(PostgresFixture fixture)
    : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    public async Task InitializeAsync()
    {
        await fixture.ResetAsync();

        // The run row references a project; these tests seed runs directly rather than through the
        // endpoint, so they seed the project the row is bound to. SPEC §10, ADR-0030.
        await using var db = await fixture.CreateDbContextAsync();
        _projectId = await TestProjects.SeedAsync(db);
        await TestTasks.SeedAsync(db, _projectId);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private static long _projectId;

    private async Task<ControlPlaneDbContext> CreateDbContextAsync() => await fixture.CreateDbContextAsync();

    [Fact]
    public async Task TwoWriters_CannotWriteTheSameSequence_EvenWithoutTheRunLock()
    {
        // The guard is the index, not a read: two contexts that both believe sequence 1 is free insert
        // it directly. One commits, one collides. Dropping the unique index makes both succeed and
        // this test fail, which is exactly what it is here to catch. SPEC §10, ADR-0023.
        await using var seed = await CreateDbContextAsync();
        seed.AgentRuns.Add(AgentRunRecord.FromDomain(new AgentRun
        {
            RunId = 1,
            ProjectId = _projectId,
            TaskId = 1,
            RequirementsRevision = 1,
            RepositoryUrl = "https://github.com/acme/repo.git",
            Branch = "main",
            Instruction = "do the work",
            AgentId = "developer",
            AttemptId = "attempt-1",
            Deadline = Now.AddHours(1),
            CreatedAt = Now,
        }));
        await seed.SaveChangesAsync();

        async Task<Exception?> InsertAtSequenceOneAsync()
        {
            await using var db = await CreateDbContextAsync();
            db.AgentEvents.Add(new AgentEventRecord
            {
                RunId = 1,
                Sequence = 1,
                Type = AgentEventNames.RunStarted,
                Source = AgentEventSource.Observed,
                OccurredAt = Now,
            });

            try
            {
                await db.SaveChangesAsync();
                return null;
            }
            catch (Exception ex)
            {
                return ex;
            }
        }

        var results = await Task.WhenAll(InsertAtSequenceOneAsync(), InsertAtSequenceOneAsync());

        Assert.Single(results, ex => ex is null);

        // Asserted on the database's own error rather than a helper, so the test names the index that
        // does the work and does not depend on internals of the store.
        var collision = Assert.IsType<DbUpdateException>(Assert.Single(results, ex => ex is not null));
        var postgres = Assert.IsType<PostgresException>(collision.InnerException);
        Assert.Equal(PostgresErrorCodes.UniqueViolation, postgres.SqlState);
        Assert.Equal("IX_agent_events_RunId_Sequence", postgres.ConstraintName);

        await using var verify = await CreateDbContextAsync();
        Assert.Single(await verify.AgentEvents.ToListAsync());
    }

    [Fact]
    public async Task WritersShareOnePerRunStream_SoCreateIsOneAndTheCommandIsTwo()
    {
        var store = new PostgresAgentRunStore(await CreateDbContextAsync(), NullLogger<PostgresAgentRunStore>.Instance);

        var created = await store.CreateAsync(
            new NewAgentRun
            {
                ProjectId = _projectId,
                TaskId = 1,
                RequirementsRevision = 1,
                AgentId = "developer",
                AttemptId = "attempt-1",
                Deadline = Now.AddHours(1),
                CreatedAt = Now,
                IdempotencyKey = "create-key",
                ActorId = "owner-1",
            },
            Now,
            default);

        Assert.IsType<CreateRunResult.Created>(created);

        await using (var db = await CreateDbContextAsync())
        {
            var run = await db.AgentRuns.SingleAsync(r => r.RunId == 1);
            run.State = AgentRunState.Running;
            await db.SaveChangesAsync();
        }

        var submitter = new PostgresAgentRunStore(await CreateDbContextAsync(), NullLogger<PostgresAgentRunStore>.Instance);
        var submission = await submitter.SubmitAsync(
            new AgentCommand
            {
                CommandId = 1,
                RunId = 1,
                Sequence = 0,
                Type = AgentCommandType.Steer,
                ActorId = "owner-1",
                IdempotencyKey = "key-1",
                ExpectedRunVersion = 0,
                CreatedAt = Now,
                ExpiresAt = Now.AddMinutes(5),
                Message = "Use PostgreSQL",
            },
            _projectId,
Now,
            default);

        Assert.IsType<CommandApplyResult.Applied>(submission.Acceptance!.Result);

        await using var verify = await CreateDbContextAsync();
        var events = await verify.AgentEvents
            .Where(e => e.RunId == 1)
            .OrderBy(e => e.Sequence)
            .ToListAsync();

        Assert.Equal([1L, 2L], events.Select(e => e.Sequence));
        Assert.Equal(AgentEventNames.RunStarted, events[0].Type);
        Assert.Equal(AgentEventNames.CommandAccepted, events[1].Type);
        Assert.All(events, e => Assert.Equal(AgentEventSource.Observed, e.Source));
    }

    [Fact]
    public async Task Read_ReportsAnUnknownRunAsNull_SoTheEndpointCanAnswer404()
    {
        var store = new PostgresAgentEventStore(await CreateDbContextAsync());

        Assert.Null(await store.ReadAsync(7544, _projectId, 0, 10, CancellationToken.None));
    }

    [Fact]
    public async Task APruneBetweenThePageReadAndTheMarkerRead_ReturnsHistoryExpired_NotAStaleEmptyPage()
    {
        long runId;

        await using (var seed = await CreateDbContextAsync())
        {
            var taskId = await TestTasks.SeedAsync(seed, _projectId);
            var run = new AgentRunRecord
            {
                ProjectId = _projectId,
                TaskId = taskId,
                RequirementsRevision = 1,
                RepositoryUrl = "https://github.com/acme/repo.git",
                Branch = "main",
                Instruction = "do the work",
                AgentId = "developer",
                AttemptId = "attempt-race-marker",
                State = AgentRunState.Finished,
                FinishedAt = Now.AddDays(-40),
                Deadline = Now.AddHours(1),
                CreatedAt = Now.AddHours(-2),
            };

            seed.AgentRuns.Add(run);
            await seed.SaveChangesAsync();
            runId = run.RunId;

            seed.AgentEvents.Add(new AgentEventRecord
            {
                RunId = runId,
                Sequence = 1,
                Type = AgentEventNames.RunStarted,
                Source = AgentEventSource.Observed,
                OccurredAt = Now.AddDays(-40),
            });
            await seed.SaveChangesAsync();
        }

        // The read is paused just before its event query runs. The prune commits in that window and
        // empties the page. Reading the marker after the page is what keeps the answer honest.
        var interceptor = new PauseBeforeEventReadInterceptor();
        await using var readDb = new ControlPlaneDbContext(fixture.BuildOptions(interceptor));
        var store = new PostgresAgentEventStore(readDb);
        var read = store.ReadAsync(runId, _projectId, 0, 10, CancellationToken.None);

        await interceptor.Reached.WaitAsync(TimeSpan.FromSeconds(30));

        await using (var pruneDb = await CreateDbContextAsync())
        {
            await new PostgresEventRetentionStore(pruneDb).PruneExpiredAsync(
                Now.AddDays(-30),
                [],
                1000,
                CancellationToken.None);
        }

        interceptor.Resume();
        var page = await read;

        Assert.NotNull(page);
        Assert.Empty(page.Events);
        Assert.True(page.HistoryExpired);
    }
}
