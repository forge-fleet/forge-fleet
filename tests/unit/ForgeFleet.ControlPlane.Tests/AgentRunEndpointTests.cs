using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ForgeFleet.ControlPlane.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// Boots the real host and drives run creation and inspection through HTTP, so the insert path a
/// real caller uses is the path under test. Seeding a row with <c>db.AgentRuns.Add</c> would leave
/// exactly that path untested. SPEC §12.3, §20.1.
/// </summary>
public sealed class AgentRunEndpointTests(PostgresFixture fixture)
    : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private ControlPlaneFactory _factory = null!;
    private HttpClient _client = null!;
    private long _taskId;
    private long _requirementsRevision;

    public async Task InitializeAsync()
    {
        await fixture.ResetAsync();
        _factory = new ControlPlaneFactory(fixture.ConnectionString);
        _client = _factory.CreateClient();
        _taskId = _factory.SeedTask();
        _requirementsRevision = Contracts.Tasks.TaskRevision.FirstRevision;
    }

    public Task DisposeAsync()
    {
        _client.Dispose();
        _factory.Dispose();
        return Task.CompletedTask;
    }

    private object Body(
        string? attemptId = null,
        long? taskId = null,
        string? agentId = "developer",
        int? durationMinutes = 30,
        long? requirementsRevision = null) => new
        {
            taskId = taskId ?? _taskId,
            requirementsRevision = requirementsRevision ?? _requirementsRevision,
            agentId,
            attemptId = attemptId ?? $"attempt-{Guid.NewGuid():n}",
            durationMinutes,
        };

    private Task<HttpResponseMessage> PostAsync(object body, string? idempotencyKey = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/agent-runs")
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
        };

        if (idempotencyKey is not null)
        {
            request.Headers.Add("Idempotency-Key", idempotencyKey);
        }

        return _client.SendAsync(request);
    }

    [Fact]
    public async Task Create_Returns201_PersistsPendingRun_AndOneRunStartedEvent()
    {
        var attemptId = $"attempt-{Guid.NewGuid():n}";
        var response = await PostAsync(Body(attemptId), $"key-{Guid.NewGuid():n}");

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        var body = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.NotNull(body);

        var runId = body["runId"]!.GetValue<long>();
        Assert.True(runId > 0, "a run id is a database-assigned identity");
        Assert.Equal("Pending", body["state"]!.GetValue<string>());
        Assert.Equal(0, body["version"]!.GetValue<long>());
        Assert.Equal(0, body["leaseEpoch"]!.GetValue<long>());
        Assert.Equal("Pending", body["cleanupStatus"]!.GetValue<string>());
        Assert.Null(body["cleanupCompletedAt"]);
        Assert.Null(body["outcome"]);
        Assert.Equal($"/v1/agent-runs/{runId.ToString(CultureInfo.InvariantCulture)}", response.Headers.Location!.ToString());

        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();

        var stored = await db.AgentRuns.SingleAsync(r => r.RunId == runId);
        Assert.Equal(attemptId, stored.AttemptId);
        Assert.Equal(Contracts.Lifecycle.AgentRunState.Pending, stored.State);
        Assert.Equal(_taskId, stored.TaskId);
        Assert.Equal(_requirementsRevision, stored.RequirementsRevision);
        Assert.Equal(TestTasks.RepositoryUrl, stored.RepositoryUrl);
        Assert.Equal(TestTasks.Branch, stored.Branch);
        Assert.Equal(TestTasks.Instruction, stored.Instruction);

        var task = await db.Tasks.SingleAsync(t => t.TaskId == _taskId);
        Assert.Equal(Contracts.Tasks.TaskState.Ready, task.State);

        var events = await db.AgentEvents.ToListAsync();
        Assert.Single(events);
        Assert.Equal(Contracts.Events.AgentEventNames.RunStarted, events[0].Type);
        Assert.Equal(runId, events[0].RunId);
    }

    [Fact]
    public async Task Create_SameIdempotencyKey_ReturnsOriginalRun_AndAddsNoRow()
    {
        var attemptId = $"attempt-{Guid.NewGuid():n}";
        var key = $"key-{Guid.NewGuid():n}";
        var body = Body(attemptId);

        var first = await PostAsync(body, key);
        var replay = await PostAsync(body, key);

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);

        // Nothing was created on the retry, so it must not claim a new resource was.
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);

        var firstBody = await first.Content.ReadFromJsonAsync<JsonObject>();
        var replayBody = await replay.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal(
            firstBody!["runId"]!.GetValue<long>(),
            replayBody!["runId"]!.GetValue<long>());

        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        Assert.Single(await db.AgentRuns.ToListAsync());
        Assert.Single(await db.AgentEvents.ToListAsync());
    }

    [Fact]
    public async Task Create_SecondKeyForSameAttempt_Is409_AndAddsNoRow()
    {
        var attemptId = $"attempt-{Guid.NewGuid():n}";

        var first = await PostAsync(Body(attemptId), $"key-{Guid.NewGuid():n}");
        var second = await PostAsync(Body(attemptId), $"key-{Guid.NewGuid():n}");

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);

        var problem = await second.Content.ReadFromJsonAsync<JsonObject>();
        Assert.NotNull(problem);
        Assert.Equal("AttemptAlreadyHasRun", problem["reason"]?.GetValue<string>());

        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        Assert.Single(await db.AgentRuns.ToListAsync());
        Assert.Single(await db.AgentEvents.ToListAsync());
    }

    [Fact]
    public async Task Create_SameKeyForDifferentTaskOnTheSameAttempt_Is409()
    {
        // The attempt is the identity of a run, so the key cannot be replayed onto different work.
        var attemptId = $"attempt-{Guid.NewGuid():n}";
        var key = $"key-{Guid.NewGuid():n}";

        var otherTaskId = _factory.SeedTask();
        var first = await PostAsync(Body(attemptId), key);
        var second = await PostAsync(Body(attemptId, taskId: otherTaskId), key);

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
    }

    [Fact]
    public async Task Create_AbsoluteDeadline_IsHonoured()
    {
        var deadline = DateTimeOffset.UtcNow.AddMinutes(45);

        var response = await SendWithKeyAsync(
            new
            {
                taskId = _taskId,
                requirementsRevision = _requirementsRevision,
                agentId = "developer",
                attemptId = $"attempt-{Guid.NewGuid():n}",
                deadline,
            },
            $"key-{Guid.NewGuid():n}");

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        var body = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.NotNull(body);
        Assert.Equal(
            deadline.ToUnixTimeSeconds(),
            DateTimeOffset.Parse(
                body["deadline"]!.GetValue<string>(),
                CultureInfo.InvariantCulture).ToUnixTimeSeconds());
    }

    [Fact]
    public async Task Create_BothDeadlineForms_Is400()
    {
        var response = await PostAsync(
            new
            {
                taskId = _taskId,
                requirementsRevision = _requirementsRevision,
                agentId = "developer",
                attemptId = $"attempt-{Guid.NewGuid():n}",
                durationMinutes = 10,
                deadline = DateTimeOffset.UtcNow.AddMinutes(10),
            },
            $"key-{Guid.NewGuid():n}");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Create_PastDeadline_Is400_WithAStableReason()
    {
        var response = await PostAsync(
            new
            {
                taskId = _taskId,
                requirementsRevision = _requirementsRevision,
                agentId = "developer",
                attemptId = $"attempt-{Guid.NewGuid():n}",
                deadline = DateTimeOffset.UtcNow.AddMinutes(-1),
            },
            $"key-{Guid.NewGuid():n}");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.NotNull(problem);
        Assert.Equal("DeadlineNotInFuture", problem["reason"]?.GetValue<string>());
    }

    [Fact]
    public async Task Create_ClientSuppliedStateOrVersion_IsRefused_NotIgnored()
    {
        var response = await PostAsync(
            new
            {
                taskId = _taskId,
                requirementsRevision = _requirementsRevision,
                agentId = "developer",
                attemptId = $"attempt-{Guid.NewGuid():n}",
                durationMinutes = 10,
                state = "Running",
                version = 7,
                leaseEpoch = 3,
            },
            $"key-{Guid.NewGuid():n}");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.NotNull(problem);
        Assert.Contains("state", problem["detail"]?.GetValue<string>());
    }

    [Fact]
    public async Task Create_MissingIdempotencyKey_Is400()
    {
        var response = await PostAsync(Body());

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Create_MissingAttemptId_Is400()
    {
        var response = await PostAsync(
            new { taskId = _taskId, requirementsRevision = _requirementsRevision, agentId = "developer", durationMinutes = 10 },
            $"key-{Guid.NewGuid():n}");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Create_OverLongIdempotencyKey_Is400_NotAnUnhandled500()
    {
        // The column is varchar(200); before validation this reached SaveChanges and surfaced as an
        // unhandled 500 that every retry repeated. SPEC §16.3.
        var response = await PostAsync(Body(), new string('k', 201));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Create_OverLongAttemptId_Is400_NotABtreeOverflow()
    {
        // A btree index row is limited to ~2704 bytes; a long id failed deep inside the unique index
        // insert. The Gateway caps the same value at 200, so anything longer could not be minted a
        // token anyway. SPEC §10, §15.1.
        var response = await PostAsync(
            Body($"attempt-{new string('x', 3000)}"),
            $"key-{Guid.NewGuid():n}");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Theory]
    [InlineData("\0")]
    [InlineData("ab\0cd")]
    [InlineData("tab\there")]
    public async Task Create_ControlCharacterInIdentifier_Is400_NotAnEncodingError(string attemptId)
    {
        // PostgreSQL's text type refuses a NUL (22021), which surfaced as an unhandled 500. A control
        // character is a bad request, refused before the insert. SPEC §16.3.
        var response = await PostAsync(Body(attemptId), $"key-{Guid.NewGuid():n}");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.NotNull(problem);
        Assert.Equal("InvalidCharacter", problem["reason"]?.GetValue<string>());
    }

    [Fact]
    public async Task Create_MissingField_Is400_WithAStableReason()
    {
        var response = await PostAsync(
            new { taskId = _taskId, requirementsRevision = _requirementsRevision, agentId = "developer", durationMinutes = 10 },
            $"key-{Guid.NewGuid():n}");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.NotNull(problem);
        Assert.Equal("RequiredFieldMissing", problem["reason"]?.GetValue<string>());
    }

    [Fact]
    public async Task Create_MissingTaskId_Is400_WithAStableReason()
    {
        var response = await PostAsync(
            new
            {
                requirementsRevision = _requirementsRevision,
                agentId = "developer",
                attemptId = $"attempt-{Guid.NewGuid():n}",
                durationMinutes = 10,
            },
            $"key-{Guid.NewGuid():n}");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.NotNull(problem);
        Assert.Equal("RequiredFieldMissing", problem["reason"]?.GetValue<string>());
    }

    [Fact]
    public async Task Create_MissingRequirementsRevision_Is400_WithAStableReason()
    {
        var response = await PostAsync(
            new
            {
                taskId = _taskId,
                agentId = "developer",
                attemptId = $"attempt-{Guid.NewGuid():n}",
                durationMinutes = 10,
            },
            $"key-{Guid.NewGuid():n}");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.NotNull(problem);
        Assert.Equal("RequiredFieldMissing", problem["reason"]?.GetValue<string>());
    }

    [Fact]
    public async Task Create_UnknownTask_Is404_WithAStableReason()
    {
        var response = await PostAsync(
            Body(taskId: long.MaxValue),
            $"key-{Guid.NewGuid():n}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.NotNull(problem);
        Assert.Equal("TaskNotFound", problem["reason"]?.GetValue<string>());
    }

    [Fact]
    public async Task Create_SupersededRevision_Is409_AndWritesNoRun()
    {
        var revised = await AddRevisionAsync();
        Assert.Equal(HttpStatusCode.OK, revised.StatusCode);

        var response = await PostAsync(
            Body(requirementsRevision: _requirementsRevision),
            $"key-{Guid.NewGuid():n}");

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.NotNull(problem);
        Assert.Equal("RequirementsRevisionSuperseded", problem["reason"]?.GetValue<string>());

        await AssertNoRunWasWritten();
    }

    [Fact]
    public async Task Create_UnknownFutureRevision_Is404_AndWritesNoRun()
    {
        var response = await PostAsync(
            Body(requirementsRevision: _requirementsRevision + 1),
            $"key-{Guid.NewGuid():n}");

        // A future revision never existed, so it is not superseded by a newer one: the task itself is
        // found, but the revision it names is not. Reporting 409 would tell the caller to re-read a
        // current revision that still would not be the one it asked for.
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.NotNull(problem);
        Assert.Equal("RequirementsRevisionNotFound", problem["reason"]?.GetValue<string>());

        await AssertNoRunWasWritten();
    }

    [Fact]
    public async Task Create_RevisionThatAlreadyHasARun_Is409_AndWritesNoSecondRun()
    {
        var first = await PostAsync(Body(), $"key-{Guid.NewGuid():n}");
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);

        var second = await PostAsync(Body(), $"key-{Guid.NewGuid():n}");

        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        var problem = await second.Content.ReadFromJsonAsync<JsonObject>();
        Assert.NotNull(problem);
        Assert.Equal("TaskRevisionAlreadyHasRun", problem["reason"]?.GetValue<string>());

        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        Assert.Single(await db.AgentRuns.ToListAsync());
        Assert.Single(await db.AgentEvents.ToListAsync());
    }

    [Fact]
    public async Task Create_TaskThatIsNotReady_Is409_AndWritesNoRun()
    {
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            var task = await db.Tasks.SingleAsync(t => t.TaskId == _taskId);
            task.State = Contracts.Tasks.TaskState.Running;
            await db.SaveChangesAsync();
        }

        var response = await PostAsync(Body(), $"key-{Guid.NewGuid():n}");

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.NotNull(problem);
        Assert.Equal("TaskNotReady", problem["reason"]?.GetValue<string>());

        await AssertNoRunWasWritten();
    }

    [Fact]
    public async Task Create_SnapshotsTheRevision_SoALaterRevisionCannotChangeTheRun()
    {
        var created = await PostAsync(Body(), $"key-{Guid.NewGuid():n}");
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var runId = (await created.Content.ReadFromJsonAsync<JsonObject>())!["runId"]!.GetValue<long>();

        var revised = await AddRevisionAsync();
        Assert.Equal(HttpStatusCode.OK, revised.StatusCode);

        // The task now points elsewhere, but the accepted run keeps the instruction and branch it was
        // created with: a new revision changes future work, never work already handed out. SPEC §11.1.
        var inspection = await _client.GetAsync(
            $"/v1/agent-runs/{runId.ToString(CultureInfo.InvariantCulture)}");
        Assert.Equal(HttpStatusCode.OK, inspection.StatusCode);

        var body = await inspection.Content.ReadFromJsonAsync<JsonObject>();
        Assert.NotNull(body);
        Assert.Equal(_requirementsRevision, body["requirementsRevision"]!.GetValue<long>());
        Assert.Equal(TestTasks.RepositoryUrl, body["repositoryUrl"]!.GetValue<string>());
        Assert.Equal(TestTasks.Branch, body["branch"]!.GetValue<string>());
        Assert.Equal(TestTasks.Instruction, body["instruction"]!.GetValue<string>());

        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        var stored = await db.AgentRuns.SingleAsync(r => r.RunId == runId);
        Assert.Equal(TestTasks.RepositoryUrl, stored.RepositoryUrl);
        Assert.Equal(TestTasks.Branch, stored.Branch);
        Assert.Equal(TestTasks.Instruction, stored.Instruction);
    }

    private async Task<HttpResponseMessage> AddRevisionAsync() =>
        await _client.PostAsync(
            $"/v1/tasks/{_taskId.ToString(CultureInfo.InvariantCulture)}/revisions",
            JsonContent.Create(new
            {
                instruction = "revised requirements",
                repositoryUrl = "https://github.com/acme/other.git",
                branch = "feature",
            }));

    private async Task AssertNoRunWasWritten()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        Assert.Empty(await db.AgentRuns.ToListAsync());
        Assert.Empty(await db.AgentEvents.ToListAsync());
    }

    [Fact]
    public async Task Create_OverLongIdentifier_Is400_WithFieldTooLong()
    {
        var response = await PostAsync(
            Body($"attempt-{new string('x', 300)}"),
            $"key-{Guid.NewGuid():n}");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.NotNull(problem);
        Assert.Equal("FieldTooLong", problem["reason"]?.GetValue<string>());
    }

    [Fact]
    public async Task Create_ClientSuppliedProject_Is400_NotAccepted()
    {
        // The project is derived from the token, never the body, so naming one is an unknown field
        // rather than a request the server honours. ADR-0030.
        var response = await PostAsync(
            new
            {
                taskId = _taskId,
                requirementsRevision = _requirementsRevision,
                agentId = "developer",
                attemptId = $"attempt-{Guid.NewGuid():n}",
                durationMinutes = 10,
                projectId = 2,
            },
            $"key-{Guid.NewGuid():n}");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.NotNull(problem);
        Assert.Equal("UnsupportedField", problem["reason"]?.GetValue<string>());
        Assert.Contains("projectId", problem["detail"]?.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Create_UnknownBodyField_Is400_WithUnsupportedField()
    {
        var response = await PostAsync(
            new
            {
                taskId = _taskId,
                requirementsRevision = _requirementsRevision,
                agentId = "developer",
                attemptId = $"attempt-{Guid.NewGuid():n}",
                durationMinutes = 10,
                state = "Running",
            },
            $"key-{Guid.NewGuid():n}");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.NotNull(problem);
        Assert.Equal("UnsupportedField", problem["reason"]?.GetValue<string>());
    }

    [Fact]
    public async Task Create_DurationBeyondPolicyMaximum_Is400()
    {
        var response = await PostAsync(
            new
            {
                taskId = _taskId,
                requirementsRevision = _requirementsRevision,
                agentId = "developer",
                attemptId = $"attempt-{Guid.NewGuid():n}",
                durationMinutes = 100_000_000,
            },
            $"key-{Guid.NewGuid():n}");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Create_DeadlineBeyondPolicyMaximum_Is400()
    {
        var response = await PostAsync(
            new
            {
                taskId = _taskId,
                requirementsRevision = _requirementsRevision,
                agentId = "developer",
                attemptId = $"attempt-{Guid.NewGuid():n}",
                deadline = DateTimeOffset.Parse("9999-12-31T23:59:59+00:00", CultureInfo.InvariantCulture),
            },
            $"key-{Guid.NewGuid():n}");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Create_LateReplayOfAnAbsoluteDeadline_Is409_NotA400()
    {
        // The regression this pins: resolving the deadline before the lookup made a late retry a
        // 400, so the caller never got the run it already had and the likely next move — a new
        // attempt — is exactly the double-run the unique index exists to prevent. SPEC §3, §16.4.
        var attemptId = $"attempt-{Guid.NewGuid():n}";
        var key = $"key-{Guid.NewGuid():n}";

        var clock = _factory.Clock;

        // Captured once and resent verbatim. Recomputing it from the advanced clock would leave the
        // second request's own deadline in the future, which passes even with the old pre-lookup
        // check restored — so it would not pin the regression this test names.
        var deadline = clock.GetUtcNow().AddSeconds(2);
        var body = new
        {
            taskId = _taskId,
            requirementsRevision = _requirementsRevision,
            agentId = "developer",
            attemptId,
            deadline,
        };

        var first = await SendWithKeyAsync(body, key);
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);

        clock.Advance(TimeSpan.FromSeconds(3));

        var replay = await SendWithKeyAsync(body, key);

        // Same key, an expired run: a conflict with an explanation, never a silently revived run.
        Assert.Equal(HttpStatusCode.Conflict, replay.StatusCode);
        var problem = await replay.Content.ReadFromJsonAsync<JsonObject>();
        Assert.NotNull(problem);
        Assert.Equal("ReplayOfExpiredRun", problem["reason"]?.GetValue<string>());
    }

    [Fact]
    public async Task Create_Replay_BeforeTheDeadline_StillReturns200()
    {
        var attemptId = $"attempt-{Guid.NewGuid():n}";
        var key = $"key-{Guid.NewGuid():n}";
        var body = Body(attemptId, durationMinutes: 60);

        var first = await PostAsync(body, key);
        var replay = await PostAsync(body, key);

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
    }

    [Fact]
    public async Task Inspect_UnknownRun_Is404_WithAStableReason()
    {
        var response = await _client.GetAsync("/v1/agent-runs/987654");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.NotNull(problem);
        Assert.Equal("RunNotFound", problem["reason"]?.GetValue<string>());
    }

    [Fact]
    public async Task Create_Anonymous_Is401_AndPersistsNothing()
    {
        using var anonymousFactory = new ControlPlaneFactory(fixture.ConnectionString, authenticated: false);
        using var anonymous = anonymousFactory.CreateClient();

        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/agent-runs")
        {
            Content = new StringContent(JsonSerializer.Serialize(Body()), Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("Idempotency-Key", $"key-{Guid.NewGuid():n}");

        var response = await anonymous.SendAsync(request);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);

        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        Assert.Empty(await db.AgentRuns.ToListAsync());
    }

    [Fact]
    public async Task Inspect_ReportsPersistedState_NotADefault()
    {
        var created = await PostAsync(Body(), $"key-{Guid.NewGuid():n}");
        var runId = (await created.Content.ReadFromJsonAsync<JsonObject>())!["runId"]!.GetValue<long>();

        // Move the run outside the endpoint so inspection cannot pass by echoing Pending.
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            var stored = await db.AgentRuns.SingleAsync(r => r.RunId == runId);
            stored.State = Contracts.Lifecycle.AgentRunState.Starting;
            stored.Version = 1;
            await db.SaveChangesAsync();
        }

        var response = await _client.GetAsync($"/v1/agent-runs/{runId.ToString(CultureInfo.InvariantCulture)}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.NotNull(body);
        Assert.Equal(runId, body["runId"]!.GetValue<long>());
        Assert.Equal("Starting", body["state"]!.GetValue<string>());
        Assert.Equal(1, body["version"]!.GetValue<long>());
        Assert.False(body["hasBudget"]!.GetValue<bool>());
        Assert.NotNull(body["deadline"]);
    }

    [Fact]
    public async Task Inspect_UnknownRun_Is404()
    {
        var response = await _client.GetAsync("/v1/agent-runs/987654");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Inspect_Anonymous_Is401()
    {
        using var anonymousFactory = new ControlPlaneFactory(fixture.ConnectionString, authenticated: false);
        using var anonymous = anonymousFactory.CreateClient();

        var response = await anonymous.GetAsync("/v1/agent-runs/987654");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    private Task<HttpResponseMessage> SendWithKeyAsync(object body, string key)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/agent-runs")
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("Idempotency-Key", key);
        return _client.SendAsync(request);
    }
}
