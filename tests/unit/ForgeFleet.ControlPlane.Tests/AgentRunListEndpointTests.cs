using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.ControlPlane.AgentRuns;
using ForgeFleet.ControlPlane.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// Boots the real host and lists runs through HTTP, so the query, the filters, the cursor, and the
/// project scope a caller sees are the ones under test. Runs are created through the endpoint except
/// where a test needs a specific state, which it seeds directly because nothing executes a run yet.
/// SPEC §12.3, ADR-0032, §20.1.
/// </summary>
public sealed class AgentRunListEndpointTests(PostgresFixture fixture)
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

    private Task<HttpResponseMessage> ListAsync(string? query = null) =>
        _client.GetAsync($"/v1/agent-runs{query}");

    private async Task<long> CreateRunAsync(long? taskId = null, string? agentId = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/agent-runs")
        {
            Content = JsonContent.Create(new
            {
                taskId = taskId ?? _factory.SeedTask(),
                requirementsRevision = Contracts.Tasks.TaskRevision.FirstRevision,
                agentId = agentId ?? "developer",
                attemptId = $"attempt-{Guid.NewGuid():n}",
                durationMinutes = 30,
            }),
        };
        request.Headers.Add("Idempotency-Key", $"key-{Guid.NewGuid():n}");

        var response = await _client.SendAsync(request);
        response.EnsureSuccessStatusCode();

        var body = await response.Content.ReadFromJsonAsync<JsonObject>();
        return body!["runId"]!.GetValue<long>();
    }

    [Fact]
    public async Task List_ReturnsRecentRuns_NewestFirst()
    {
        var first = await CreateRunAsync();
        var second = await CreateRunAsync();

        var response = await ListAsync();
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var page = await response.Content.ReadFromJsonAsync<JsonObject>();
        var runs = page!["runs"]!.AsArray();

        Assert.Equal(2, runs.Count);
        // Newest first: the second create has the larger run id and leads the page.
        Assert.Equal(second, runs[0]!["runId"]!.GetValue<long>());
        Assert.Equal(first, runs[1]!["runId"]!.GetValue<long>());
        Assert.False(page["hasMore"]!.GetValue<bool>());
    }

    [Fact]
    public async Task List_Summary_CarriesNoFieldTheListDoesNotNeed()
    {
        await CreateRunAsync();

        var page = await (await ListAsync()).Content.ReadFromJsonAsync<JsonObject>();
        var run = page!["runs"]!.AsArray()[0]!.AsObject();

        // The row an inspection would carry, but a list must not: credential metadata, workspace,
        // runtime session, termination reason, and the grace bound are per-run detail. ADR-0032.
        string[] forbidden =
        [
            "workspaceId",
            "runtimeSessionId",
            "terminationReason",
            "graceExpiresAt",
            "credentialExpiresAt",
            "credentialRequestLimit",
            "credentialMaxConcurrentRequests",
            "credentialInputTokenLimit",
            "credentialOutputTokenLimit",
        ];

        foreach (var field in forbidden)
        {
            Assert.False(run.ContainsKey(field), $"the summary must not carry '{field}'");
        }

        // And the fields it does need are present.
        Assert.True(run.ContainsKey("runId"));
        Assert.True(run.ContainsKey("state"));
        Assert.True(run.ContainsKey("createdAt"));
        Assert.True(run.ContainsKey("deadline"));
        Assert.True(run.ContainsKey("leaseHeartbeatAt"));
        Assert.True(run.ContainsKey("leaseExpiresAt"));
    }

    [Fact]
    public async Task List_ReportsTheLiveLeaseHeartbeatAndExpiry()
    {
        var runId = 4322L;
        _factory.SeedRun(runId, AgentRunState.Running);

        var heartbeat = DateTimeOffset.UtcNow.AddMinutes(-2);
        var expires = heartbeat.AddMinutes(1);

        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            var attemptId = await db.AgentRuns
                .Where(r => r.RunId == runId)
                .Select(r => r.AttemptId)
                .SingleAsync();

            db.Leases.Add(new LeaseRecord
            {
                RunId = runId,
                AttemptId = attemptId,
                WorkerId = "worker-1",
                LeaseEpoch = 1,
                HeartbeatAt = heartbeat,
                ExpiresAt = expires,
            });
            await db.SaveChangesAsync();
        }

        var page = await (await ListAsync("?state=Running")).Content.ReadFromJsonAsync<JsonObject>();
        var run = page!["runs"]!.AsArray().Single(r => r!["runId"]!.GetValue<long>() == runId)!;

        // The surface can distinguish a lapsed heartbeat from a run that never had a lease, without
        // inventing an offline state from a local clock over a missing field. SPEC §16.10.
        Assert.Equal(
            heartbeat.ToUnixTimeMilliseconds(),
            DateTimeOffset.Parse(
                run["leaseHeartbeatAt"]!.GetValue<string>(),
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind).ToUnixTimeMilliseconds());
        Assert.Equal(
            expires.ToUnixTimeMilliseconds(),
            DateTimeOffset.Parse(
                run["leaseExpiresAt"]!.GetValue<string>(),
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind).ToUnixTimeMilliseconds());
    }

    [Fact]
    public async Task Paging_StaysStable_UnderAConcurrentCreate()
    {
        // Three runs exist before paging begins; one is inserted while the caller is between pages.
        for (var i = 0; i < 3; i++)
        {
            await CreateRunAsync();
        }

        var first = await (await ListAsync("?max=2")).Content.ReadFromJsonAsync<JsonObject>();
        var firstIds = first!["runs"]!.AsArray().Select(r => r!["runId"]!.GetValue<long>()).ToList();
        Assert.Equal(2, firstIds.Count);
        Assert.True(first["hasMore"]!.GetValue<bool>());

        var cursor = first["nextRunId"]!.GetValue<long>();

        // A run created after the first page gets a larger id, so it sorts below the cursor and cannot
        // be paged over, skipped, or repeated. It is the newest run, which the caller has already passed.
        var concurrent = await CreateRunAsync();
        Assert.True(concurrent > firstIds[0], "a later create always has the larger id");

        var rest = await (await ListAsync($"?max=2&after={cursor.ToString(CultureInfo.InvariantCulture)}"))
            .Content.ReadFromJsonAsync<JsonObject>();
        var restIds = rest!["runs"]!.AsArray().Select(r => r!["runId"]!.GetValue<long>()).ToList();

        // Together the pages are exactly the three pre-existing runs, each once, and never the
        // concurrent one — the row the caller would have to re-read to see it does not exist yet.
        var paged = firstIds.Concat(restIds).ToList();
        Assert.Equal(3, paged.Count);
        Assert.Equal(paged.Count, paged.Distinct().Count());
        Assert.DoesNotContain(concurrent, paged);
        Assert.False(rest["hasMore"]!.GetValue<bool>());
    }

    [Fact]
    public async Task List_FiltersByState()
    {
        await CreateRunAsync();
        var seeded = 4321L;
        _factory.SeedRun(seeded, AgentRunState.Running);

        var running = await (await ListAsync("?state=Running")).Content.ReadFromJsonAsync<JsonObject>();
        var runs = running!["runs"]!.AsArray();
        Assert.Single(runs);
        Assert.Equal(seeded, runs[0]!["runId"]!.GetValue<long>());
        Assert.Equal(nameof(AgentRunState.Running), runs[0]!["state"]!.GetValue<string>());

        // An unknown state is refused, not silently ignored into a full list. A numeric value is refused
        // too: Enum.TryParse would accept it as a state the caller never named. SPEC §16.3.
        Assert.Equal(HttpStatusCode.BadRequest, (await ListAsync("?state=Nonsense")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await ListAsync("?state=2")).StatusCode);
    }

    [Fact]
    public async Task List_FiltersByTaskAgentAndAttempt()
    {
        var taskA = _factory.SeedTask();
        var taskB = _factory.SeedTask();
        var wanted = await CreateRunAsync(taskId: taskA, agentId: "developer");
        await CreateRunAsync(taskId: taskB, agentId: "reviewer");

        var byTask = await (await ListAsync($"?taskId={taskA.ToString(CultureInfo.InvariantCulture)}")).Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal(wanted, Assert.Single(byTask!["runs"]!.AsArray())!["runId"]!.GetValue<long>());

        var byAgent = await (await ListAsync("?agentId=reviewer")).Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal(taskB, Assert.Single(byAgent!["runs"]!.AsArray())!["taskId"]!.GetValue<long>());

        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        var attemptId = await db.AgentRuns.Where(r => r.RunId == wanted).Select(r => r.AttemptId).SingleAsync();

        var byAttempt = await (await ListAsync($"?attemptId={Uri.EscapeDataString(attemptId)}"))
            .Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal(wanted, Assert.Single(byAttempt!["runs"]!.AsArray())!["runId"]!.GetValue<long>());
    }

    [Fact]
    public async Task List_FiltersByCreatedAfter()
    {
        var old = await CreateRunAsync();

        // Move the first run's creation far into the past, then create a second now.
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            var row = await db.AgentRuns.SingleAsync(r => r.RunId == old);
            row.CreatedAt = DateTimeOffset.UtcNow.AddDays(-2);
            await db.SaveChangesAsync();
        }

        var recent = await CreateRunAsync();
        var cutoff = DateTimeOffset.UtcNow.AddDays(-1).ToString("O", CultureInfo.InvariantCulture);

        var page = await (await ListAsync($"?createdAfter={Uri.EscapeDataString(cutoff)}"))
            .Content.ReadFromJsonAsync<JsonObject>();
        var runs = page!["runs"]!.AsArray();
        Assert.Equal(recent, Assert.Single(runs)!["runId"]!.GetValue<long>());
    }

    [Fact]
    public async Task List_OnlyShowsTheCallersProject()
    {
        // A run created by another owner's project must never appear here, even though the collection is
        // the caller's own. The project filter is the tenancy boundary. SPEC §9.1, ADR-0030.
        using var otherFactory = new ControlPlaneFactory(
            fixture.ConnectionString, subject: "owner-other", scoping: ProjectScopingOptions.NoClaim);
        using var otherClient = otherFactory.CreateClient();

        var projectId = await CreateProjectAsync(otherClient);
        using var otherRunFactory = new ControlPlaneFactory(
            fixture.ConnectionString,
            subject: "owner-other",
            scoping: ProjectScopingOptions.For(projectId, "owner-other"));
        using var otherRunClient = otherRunFactory.CreateClient();
        await CreateRunForAsync(otherRunClient, projectId);

        // The caller's own project has none of them.
        var page = await (await ListAsync()).Content.ReadFromJsonAsync<JsonObject>();
        Assert.Empty(page!["runs"]!.AsArray());
    }

    [Fact]
    public async Task List_AnonymousCaller_Is401()
    {
        using var anonymousFactory = new ControlPlaneFactory(fixture.ConnectionString, authenticated: false);
        using var anonymous = anonymousFactory.CreateClient();

        var response = await anonymous.GetAsync("/v1/agent-runs");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task List_NegativeCursorOrMax_Is400()
    {
        Assert.Equal(HttpStatusCode.BadRequest, (await ListAsync("?after=-1")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await ListAsync("?max=0")).StatusCode);
    }

    [Fact]
    public async Task List_PageSizeDefaultsAndIsCapped()
    {
        // Seed directly so the bound, not the writes, decides the page size.
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            var taskId = await TestTasks.SeedAsync(
                db,
                _factory.ProjectId,
                revisions: AgentRunListEndpoints.MaxPageSize + 5);
            for (var i = 0; i < AgentRunListEndpoints.MaxPageSize + 5; i++)
            {
                db.AgentRuns.Add(new AgentRunRecord
                {
                    RunId = i + 1,
                    ProjectId = _factory.ProjectId,
                    TaskId = taskId,
                    RequirementsRevision = i + 1,
                    RepositoryUrl = TestTasks.RepositoryUrl,
                    Branch = TestTasks.Branch,
                    Instruction = TestTasks.Instruction,
                    AgentId = "developer",
                    AttemptId = $"attempt-seed-{i.ToString(CultureInfo.InvariantCulture)}",
                    State = AgentRunState.Pending,
                    CleanupStatus = CleanupStatus.Pending,
                    Deadline = DateTimeOffset.UtcNow.AddHours(1),
                    CreatedAt = DateTimeOffset.UtcNow,
                });
            }

            await db.SaveChangesAsync();
        }

        var defaulted = await (await ListAsync()).Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal(AgentRunListEndpoints.DefaultPageSize, defaulted!["runs"]!.AsArray().Count);
        Assert.True(defaulted["hasMore"]!.GetValue<bool>());

        var capped = await (await ListAsync("?max=100000")).Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal(AgentRunListEndpoints.MaxPageSize, capped!["runs"]!.AsArray().Count);
        Assert.True(capped["hasMore"]!.GetValue<bool>());
    }

    private static async Task<long> CreateProjectAsync(HttpClient client)
    {
        var response = await client.PostAsync(
            "/v1/projects",
            JsonContent.Create(new { displayName = "Other project" }));
        response.EnsureSuccessStatusCode();

        var body = await response.Content.ReadFromJsonAsync<JsonObject>();
        return body!["projectId"]!.GetValue<long>();
    }

    private static async Task<long> CreateTaskAsync(HttpClient client, long projectId)
    {
        var response = await client.PostAsync(
            $"/v1/projects/{projectId.ToString(CultureInfo.InvariantCulture)}/tasks",
            JsonContent.Create(new
            {
                instruction = "do the work",
                repositoryUrl = TestTasks.RepositoryUrl,
                branch = TestTasks.Branch,
            }));
        response.EnsureSuccessStatusCode();

        var body = await response.Content.ReadFromJsonAsync<JsonObject>();
        return body!["taskId"]!.GetValue<long>();
    }

    private static async Task CreateRunForAsync(HttpClient client, long projectId)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/agent-runs")
        {
            Content = JsonContent.Create(new
            {
                taskId = await CreateTaskAsync(client, projectId),
                requirementsRevision = Contracts.Tasks.TaskRevision.FirstRevision,
                agentId = "developer",
                attemptId = $"attempt-{Guid.NewGuid():n}",
                durationMinutes = 30,
            }),
        };
        request.Headers.Add("Idempotency-Key", $"key-{Guid.NewGuid():n}");

        var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();
    }
}
