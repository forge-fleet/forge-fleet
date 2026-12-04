using System.Globalization;
using System.Net;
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

    public async Task InitializeAsync()
    {
        await fixture.ResetAsync();
        _factory = new ControlPlaneFactory(fixture.ConnectionString);
        _client = _factory.CreateClient();
    }

    public Task DisposeAsync()
    {
        _client.Dispose();
        _factory.Dispose();
        return Task.CompletedTask;
    }

    private static object Body(
        string? attemptId = null,
        string? taskId = "task-1",
        string? agentId = "developer",
        int? durationMinutes = 30) => new
        {
            taskId,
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

        var runId = body["runId"]!.GetValue<string>();
        Assert.StartsWith("run-", runId);
        Assert.Equal("Pending", body["state"]!.GetValue<string>());
        Assert.Equal(0, body["version"]!.GetValue<long>());
        Assert.Equal(0, body["leaseEpoch"]!.GetValue<long>());
        Assert.Equal("Pending", body["cleanupStatus"]!.GetValue<string>());
        Assert.Null(body["outcome"]);
        Assert.Equal($"/v1/agent-runs/{runId}", response.Headers.Location!.ToString());

        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();

        var stored = await db.AgentRuns.SingleAsync(r => r.RunId == runId);
        Assert.Equal(attemptId, stored.AttemptId);
        Assert.Equal(Contracts.Lifecycle.AgentRunState.Pending, stored.State);

        var events = await db.Outbox.ToListAsync();
        Assert.Single(events);
        Assert.Equal(Contracts.Events.AgentEventNames.RunStarted, events[0].EventType);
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
            firstBody!["runId"]!.GetValue<string>(),
            replayBody!["runId"]!.GetValue<string>());

        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        Assert.Single(await db.AgentRuns.ToListAsync());
        Assert.Single(await db.Outbox.ToListAsync());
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
        Assert.Equal("AttemptAlreadyHasRun", problem!["reason"]!.GetValue<string>());

        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        Assert.Single(await db.AgentRuns.ToListAsync());
        Assert.Single(await db.Outbox.ToListAsync());
    }

    [Fact]
    public async Task Create_SameKeyForDifferentTaskOnTheSameAttempt_Is409()
    {
        // The attempt is the identity of a run, so the key cannot be replayed onto different work.
        var attemptId = $"attempt-{Guid.NewGuid():n}";
        var key = $"key-{Guid.NewGuid():n}";

        var first = await PostAsync(Body(attemptId, taskId: "task-a"), key);
        var second = await PostAsync(Body(attemptId, taskId: "task-b"), key);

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
                taskId = "task-1",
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
                taskId = "task-1",
                agentId = "developer",
                attemptId = $"attempt-{Guid.NewGuid():n}",
                durationMinutes = 10,
                deadline = DateTimeOffset.UtcNow.AddMinutes(10),
            },
            $"key-{Guid.NewGuid():n}");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Create_PastDeadline_Is400()
    {
        var response = await PostAsync(
            new
            {
                taskId = "task-1",
                agentId = "developer",
                attemptId = $"attempt-{Guid.NewGuid():n}",
                deadline = DateTimeOffset.UtcNow.AddMinutes(-1),
            },
            $"key-{Guid.NewGuid():n}");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Create_ClientSuppliedStateOrVersion_IsRefused_NotIgnored()
    {
        var response = await PostAsync(
            new
            {
                taskId = "task-1",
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
        Assert.Contains("state", problem!["detail"]!.GetValue<string>());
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
            new { taskId = "task-1", agentId = "developer", durationMinutes = 10 },
            $"key-{Guid.NewGuid():n}");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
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
        var runId = (await created.Content.ReadFromJsonAsync<JsonObject>())!["runId"]!.GetValue<string>();

        // Move the run outside the endpoint so inspection cannot pass by echoing Pending.
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            var stored = await db.AgentRuns.SingleAsync(r => r.RunId == runId);
            stored.State = Contracts.Lifecycle.AgentRunState.Starting;
            stored.Version = 1;
            await db.SaveChangesAsync();
        }

        var response = await _client.GetAsync($"/v1/agent-runs/{runId}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.NotNull(body);
        Assert.Equal(runId, body["runId"]!.GetValue<string>());
        Assert.Equal("Starting", body["state"]!.GetValue<string>());
        Assert.Equal(1, body["version"]!.GetValue<long>());
        Assert.False(body["hasBudget"]!.GetValue<bool>());
        Assert.NotNull(body["deadline"]);
    }

    [Fact]
    public async Task Inspect_UnknownRun_Is404()
    {
        var response = await _client.GetAsync("/v1/agent-runs/run-does-not-exist");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Inspect_Anonymous_Is401()
    {
        using var anonymousFactory = new ControlPlaneFactory(fixture.ConnectionString, authenticated: false);
        using var anonymous = anonymousFactory.CreateClient();

        var response = await anonymous.GetAsync("/v1/agent-runs/run-any");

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
