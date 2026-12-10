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
/// The scoping [ADR-0030](../../../docs/adr/0030-project-binding-and-scoped-run-reads.md) promises:
/// a run created in one project is invisible to a token bound to another, and every operator read —
/// the run, its events, one of its commands — answers <c>404</c> rather than <c>403</c>, because a
/// <c>403</c> would confirm the id exists. Two projects with two owners is the shape [LC-08] needs.
/// SPEC §9.1, §12.3, §20.2.
/// </summary>
public sealed class ProjectScopingTests(PostgresFixture fixture)
    : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    public async Task InitializeAsync() => await fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    private ControlPlaneFactory FactoryFor(long project, string owner) =>
        new(fixture.ConnectionString, subject: owner, scoping: ProjectScopingOptions.For(project, owner));

    [Fact]
    public async Task TwoProjects_WithTwoOwners_CanBeCreated_AndEachReadsOnlyItsOwnRun()
    {
        // Both projects are created through the API, one per owner, which is what makes "PM manages
        // another run" expressible at all. SPEC §20.2 (LC-08). Project creation needs no project claim;
        // runs do, so the owners' tokens are built once each project's id is known.
        using var bootstrapA = new ControlPlaneFactory(
            fixture.ConnectionString, subject: "owner-a", scoping: ProjectScopingOptions.NoClaim);
        using var bootstrapAClient = bootstrapA.CreateClient();
        using var bootstrapB = new ControlPlaneFactory(
            fixture.ConnectionString, subject: "owner-b", scoping: ProjectScopingOptions.NoClaim);
        using var bootstrapBClient = bootstrapB.CreateClient();

        var projectA = await CreateProjectAsync(bootstrapAClient);
        var projectB = await CreateProjectAsync(bootstrapBClient);
        Assert.NotEqual(projectA, projectB);

        using var readerA = FactoryFor(projectA, "owner-a");
        using var readerAClient = readerA.CreateClient();
        using var readerB = FactoryFor(projectB, "owner-b");
        using var readerBClient = readerB.CreateClient();

        var runA = await CreateRunAsync(readerAClient, readerA);
        var commandA = await SubmitSteerAsync(readerA, runA);

        // Project A reads its own run.
        Assert.Equal(HttpStatusCode.OK, (await readerAClient.GetAsync($"/v1/agent-runs/{runA}")).StatusCode);

        // Project B gets 404 — not 403 — for the run, its events, and a command inspection. A 403 would
        // confirm the run exists, which is the enumeration oracle scoping exists to close.
        var foreignRun = await readerBClient.GetAsync($"/v1/agent-runs/{runA}");
        Assert.Equal(HttpStatusCode.NotFound, foreignRun.StatusCode);
        Assert.Equal(
            "RunNotFound",
            (await foreignRun.Content.ReadFromJsonAsync<JsonObject>())!["reason"]!.GetValue<string>());

        Assert.Equal(HttpStatusCode.NotFound, (await readerBClient.GetAsync($"/v1/agent-runs/{runA}/events")).StatusCode);

        // A command that really exists on A's run: project A reads it, project B is told it does not
        // exist. A nonexistent id would prove nothing, because a scoped and an unscoped read both 404.
        Assert.Equal(
            HttpStatusCode.OK,
            (await readerAClient.GetAsync($"/v1/agent-runs/{runA}/commands/{commandA}")).StatusCode);
        Assert.Equal(
            HttpStatusCode.NotFound,
            (await readerBClient.GetAsync($"/v1/agent-runs/{runA}/commands/{commandA}")).StatusCode);
    }

    [Fact]
    public async Task TokenWithNoProjectClaim_Is403_RatherThanDefaulted()
    {
        using var owner = new ControlPlaneFactory(
            fixture.ConnectionString, subject: "owner-a", scoping: ProjectScopingOptions.NoClaim);
        using var ownerClient = owner.CreateClient();
        await CreateProjectAsync(ownerClient);

        // A token issued before projects existed names none. Defaulting it into some project would file
        // one caller's run under another's visibility, so it is refused. ADR-0030.
        using var noClaim = new ControlPlaneFactory(
            fixture.ConnectionString, subject: "owner-a", scoping: ProjectScopingOptions.NoClaim);
        using var client = noClaim.CreateClient();

        var response = await PostRunAsync(client);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task CreateInAnotherProject_WithTheSameAttemptId_Is409_AndNeverReturnsTheOwnersRun()
    {
        // The attempt lookup is global because the unique index is. A caller in project B naming project
        // A's attempt id must not receive A's run — with the key it is a cross-tenant leak, with a fresh
        // key it is an existence oracle. Both answers are the same 409 a duplicate gets. ADR-0030.
        using var bootstrapA = new ControlPlaneFactory(
            fixture.ConnectionString, subject: "owner-a", scoping: ProjectScopingOptions.NoClaim);
        using var bootstrapAClient = bootstrapA.CreateClient();
        using var bootstrapB = new ControlPlaneFactory(
            fixture.ConnectionString, subject: "owner-b", scoping: ProjectScopingOptions.NoClaim);
        using var bootstrapBClient = bootstrapB.CreateClient();

        var projectA = await CreateProjectAsync(bootstrapAClient);
        var projectB = await CreateProjectAsync(bootstrapBClient);

        using var ownerA = FactoryFor(projectA, "owner-a");
        using var clientA = ownerA.CreateClient();
        using var ownerB = FactoryFor(projectB, "owner-b");
        using var clientB = ownerB.CreateClient();

        var taskId = ownerA.SeedTask();
        var attemptId = $"attempt-{Guid.NewGuid():n}";
        var key = $"key-{Guid.NewGuid():n}";
        var created = await PostRunAsync(clientA, attemptId, key, taskId);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);

        // Same attempt, same key, same task and agent, different project: a conflict, and no body. The
        // attempt lookup is global, so B learns only that the attempt is taken, never returns A's run.
        var sameKey = await PostRunAsync(clientB, attemptId, key, taskId);
        Assert.Equal(HttpStatusCode.Conflict, sameKey.StatusCode);
        Assert.Equal(
            HttpStatusCode.Conflict,
            (await PostRunAsync(clientB, attemptId, $"key-{Guid.NewGuid():n}", taskId)).StatusCode);
    }

    [Fact]
    public async Task CreateWithAnotherProjectsTask_AndAFreshAttempt_Is404_AndWritesNothing()
    {
        // The attempt lookup is global, so a reused attempt returns before the task's project is checked.
        // A fresh attempt and key reach that check: B naming A's task must get the same 404 as an unknown
        // task, and no run or event may be written into either project. ADR-0030.
        using var bootstrapA = new ControlPlaneFactory(
            fixture.ConnectionString, subject: "owner-a", scoping: ProjectScopingOptions.NoClaim);
        using var bootstrapAClient = bootstrapA.CreateClient();
        using var bootstrapB = new ControlPlaneFactory(
            fixture.ConnectionString, subject: "owner-b", scoping: ProjectScopingOptions.NoClaim);
        using var bootstrapBClient = bootstrapB.CreateClient();

        var projectA = await CreateProjectAsync(bootstrapAClient);
        var projectB = await CreateProjectAsync(bootstrapBClient);

        using var ownerA = FactoryFor(projectA, "owner-a");
        using var ownerB = FactoryFor(projectB, "owner-b");
        using var clientB = ownerB.CreateClient();

        var taskId = ownerA.SeedTask();
        var attemptId = $"attempt-{Guid.NewGuid():n}";
        var response = await PostRunAsync(clientB, attemptId, $"key-{Guid.NewGuid():n}", taskId);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.NotNull(problem);
        Assert.Equal("TaskNotFound", problem["reason"]?.GetValue<string>());

        using (var scope = ownerA.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            Assert.Empty(await db.AgentRuns.Where(r => r.ProjectId == projectA).ToListAsync());
            Assert.Empty(await db.AgentEvents.ToListAsync());
        }

        using (var scope = ownerB.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            Assert.Empty(await db.AgentRuns.Where(r => r.ProjectId == projectB).ToListAsync());
        }
    }

    [Fact]
    public async Task SubmittingACommandToAnotherProjectsRun_Is404_AndWritesNothing()
    {
        // The write side is scoped like the read side: a Steer aimed at A's run from a token bound to B
        // is refused 404 and persists no command row. Without the project predicate on SubmitAsync this
        // returns 202, which is the cross-tenant write LC-08 names. ADR-0030.
        using var bootstrapA = new ControlPlaneFactory(
            fixture.ConnectionString, subject: "owner-a", scoping: ProjectScopingOptions.NoClaim);
        using var bootstrapAClient = bootstrapA.CreateClient();
        using var bootstrapB = new ControlPlaneFactory(
            fixture.ConnectionString, subject: "owner-b", scoping: ProjectScopingOptions.NoClaim);
        using var bootstrapBClient = bootstrapB.CreateClient();

        var projectA = await CreateProjectAsync(bootstrapAClient);
        var projectB = await CreateProjectAsync(bootstrapBClient);

        using var ownerA = FactoryFor(projectA, "owner-a");
        using var clientA = ownerA.CreateClient();
        using var ownerB = FactoryFor(projectB, "owner-b");
        using var clientB = ownerB.CreateClient();

        var runA = await CreateRunAsync(clientA, ownerA);
        MoveToRunning(ownerA, runA);

        using var request = new HttpRequestMessage(HttpMethod.Post, $"/v1/agent-runs/{runA}/commands")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new { type = "Steer", message = "hi", expectedRunVersion = 2L }),
                Encoding.UTF8,
                "application/json"),
        };
        request.Headers.Add("Idempotency-Key", $"steer-{Guid.NewGuid():n}");

        var foreign = await clientB.SendAsync(request);
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);

        await using var scope = ownerA.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        Assert.Empty(await db.Commands.Where(c => c.RunId == runA).ToListAsync());
    }

    [Fact]
    public async Task TokenNamingTwoProjects_Is403_RatherThanPickingOne()
    {
        using var owner = new ControlPlaneFactory(
            fixture.ConnectionString, subject: "owner-a", scoping: ProjectScopingOptions.NoClaim);
        using var ownerClient = owner.CreateClient();
        var projectA = await CreateProjectAsync(ownerClient);

        // Two claims are ambiguous: binding the run under whichever the server happened to read first
        // would file it in a project the caller did not choose, so the token is refused. ADR-0030.
        using var ambiguous = new ControlPlaneFactory(
            fixture.ConnectionString,
            subject: "owner-a",
            scoping: ProjectScopingOptions.For(projectA) with { ExtraClaims = ["999999"] });
        using var client = ambiguous.CreateClient();

        Assert.Equal(HttpStatusCode.Forbidden, (await PostRunAsync(client)).StatusCode);
    }

    [Fact]
    public async Task TokenNamingAnotherActorsProject_Is403()
    {
        using var owner = new ControlPlaneFactory(
            fixture.ConnectionString, subject: "owner-a", scoping: ProjectScopingOptions.NoClaim);
        using var ownerClient = owner.CreateClient();
        var projectA = await CreateProjectAsync(ownerClient);

        // The claim is a request; ownership is what grants it. An actor naming a project it does not own
        // learns the same 403 an unknown project gets. SPEC §9.1.
        using var impostor = new ControlPlaneFactory(
            fixture.ConnectionString, subject: "owner-b", scoping: ProjectScopingOptions.For(projectA));
        using var client = impostor.CreateClient();

        Assert.Equal(HttpStatusCode.Forbidden, (await PostRunAsync(client)).StatusCode);
    }

    [Fact]
    public async Task TokenNamingAnUnknownProject_Is403()
    {
        using var factory = new ControlPlaneFactory(
            fixture.ConnectionString, subject: "owner-a", scoping: ProjectScopingOptions.For(987_654));
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.Forbidden, (await PostRunAsync(client)).StatusCode);
    }

    private static async Task<long> CreateProjectAsync(HttpClient client)
    {
        var response = await client.PostAsync(
            "/v1/projects",
            new StringContent(JsonSerializer.Serialize(new { displayName = "project" }), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        var body = await response.Content.ReadFromJsonAsync<JsonObject>();
        return body!["projectId"]!.GetValue<long>();
    }

    private static async Task<long> CreateRunAsync(HttpClient client, ControlPlaneFactory factory)
    {
        var response = await PostRunAsync(
            client,
            $"attempt-{Guid.NewGuid():n}",
            $"key-{Guid.NewGuid():n}",
            factory.SeedTask());
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        var body = await response.Content.ReadFromJsonAsync<JsonObject>();
        return body!["runId"]!.GetValue<long>();
    }

    /// <summary>Moves a run to Running so a Steer is acceptable, which nothing does yet.</summary>
    private static void MoveToRunning(ControlPlaneFactory factory, long runId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        var stored = db.AgentRuns.Single(r => r.RunId == runId);
        stored.State = Contracts.Lifecycle.AgentRunState.Running;
        stored.Version = 2;
        db.SaveChanges();
    }

    /// <summary>Submits one command against a run so a foreign project has a real id to be denied.</summary>
    private static async Task<long> SubmitSteerAsync(ControlPlaneFactory factory, long runId)
    {
        // Steer is only acceptable while the run is Running, and nothing executes a run yet, so the
        // state is moved through the database. The command endpoint and its scoping stay the real path.
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            var stored = await db.AgentRuns.SingleAsync(r => r.RunId == runId);
            stored.State = Contracts.Lifecycle.AgentRunState.Running;
            stored.Version = 2;
            await db.SaveChangesAsync();
        }

        using var client = factory.CreateClient();
        var version = 2L;

        using var request = new HttpRequestMessage(HttpMethod.Post, $"/v1/agent-runs/{runId}/commands")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new { type = "Steer", message = "Use PostgreSQL.", expectedRunVersion = version }),
                Encoding.UTF8,
                "application/json"),
        };
        request.Headers.Add("Idempotency-Key", $"steer-{Guid.NewGuid():n}");

        var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();

        var body = await response.Content.ReadFromJsonAsync<JsonObject>();
        return body!["commandId"]!.GetValue<long>();
    }

    private static Task<HttpResponseMessage> PostRunAsync(HttpClient client) =>
        PostRunAsync(client, $"attempt-{Guid.NewGuid():n}", $"key-{Guid.NewGuid():n}");

    private static Task<HttpResponseMessage> PostRunAsync(
        HttpClient client,
        string attemptId,
        string key,
        // Positive so validation passes and the project refusal, not a bad body, is what these tests see.
        // The store is never reached when the project is refused.
        long taskId = long.MaxValue)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/agent-runs")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new
                {
                    taskId,
                    requirementsRevision = Contracts.Tasks.TaskRevision.FirstRevision,
                    agentId = "developer",
                    attemptId,
                    durationMinutes = 30,
                }),
                Encoding.UTF8,
                "application/json"),
        };
        request.Headers.Add("Idempotency-Key", key);
        return client.SendAsync(request);
    }
}
