using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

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
        new(fixture.ConnectionString, subject: owner, project: project, seedProject: false);

    [Fact]
    public async Task TwoProjects_WithTwoOwners_CanBeCreated_AndEachReadsOnlyItsOwnRun()
    {
        // Both projects are created through the API, one per owner, which is what makes "PM manages
        // another run" expressible at all. SPEC §20.2 (LC-08). Project creation needs no project claim;
        // runs do, so the owners' tokens are built once each project's id is known.
        using var bootstrapA = new ControlPlaneFactory(
            fixture.ConnectionString, subject: "owner-a", project: null, seedProject: false);
        using var bootstrapAClient = bootstrapA.CreateClient();
        using var bootstrapB = new ControlPlaneFactory(
            fixture.ConnectionString, subject: "owner-b", project: null, seedProject: false);
        using var bootstrapBClient = bootstrapB.CreateClient();

        var projectA = await CreateProjectAsync(bootstrapAClient);
        var projectB = await CreateProjectAsync(bootstrapBClient);
        Assert.NotEqual(projectA, projectB);

        using var readerA = FactoryFor(projectA, "owner-a");
        using var readerAClient = readerA.CreateClient();
        using var readerB = FactoryFor(projectB, "owner-b");
        using var readerBClient = readerB.CreateClient();

        var runA = await CreateRunAsync(readerAClient);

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
        Assert.Equal(
            HttpStatusCode.NotFound,
            (await readerBClient.GetAsync($"/v1/agent-runs/{runA}/commands/cmd-does-not-exist")).StatusCode);
    }

    [Fact]
    public async Task TokenWithNoProjectClaim_Is403_RatherThanDefaulted()
    {
        using var owner = new ControlPlaneFactory(
            fixture.ConnectionString, subject: "owner-a", project: null, seedProject: false);
        using var ownerClient = owner.CreateClient();
        await CreateProjectAsync(ownerClient);

        // A token issued before projects existed names none. Defaulting it into some project would file
        // one caller's run under another's visibility, so it is refused. ADR-0030.
        using var noClaim = new ControlPlaneFactory(
            fixture.ConnectionString, subject: "owner-a", project: null, seedProject: false);
        using var client = noClaim.CreateClient();

        var response = await PostRunAsync(client);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task TokenNamingAnotherActorsProject_Is403()
    {
        using var owner = new ControlPlaneFactory(
            fixture.ConnectionString, subject: "owner-a", project: null, seedProject: false);
        using var ownerClient = owner.CreateClient();
        var projectA = await CreateProjectAsync(ownerClient);

        // The claim is a request; ownership is what grants it. An actor naming a project it does not own
        // learns the same 403 an unknown project gets. SPEC §9.1.
        using var impostor = new ControlPlaneFactory(
            fixture.ConnectionString, subject: "owner-b", project: projectA, seedProject: false);
        using var client = impostor.CreateClient();

        Assert.Equal(HttpStatusCode.Forbidden, (await PostRunAsync(client)).StatusCode);
    }

    [Fact]
    public async Task TokenNamingAnUnknownProject_Is403()
    {
        using var factory = new ControlPlaneFactory(
            fixture.ConnectionString, subject: "owner-a", project: 987_654, seedProject: false);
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

    private static async Task<long> CreateRunAsync(HttpClient client)
    {
        var response = await PostRunAsync(client);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        var body = await response.Content.ReadFromJsonAsync<JsonObject>();
        return body!["runId"]!.GetValue<long>();
    }

    private static Task<HttpResponseMessage> PostRunAsync(HttpClient client)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/agent-runs")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new
                {
                    taskId = "task-1",
                    agentId = "developer",
                    attemptId = $"attempt-{Guid.NewGuid():n}",
                    durationMinutes = 30,
                }),
                Encoding.UTF8,
                "application/json"),
        };
        request.Headers.Add("Idempotency-Key", $"key-{Guid.NewGuid():n}");
        return client.SendAsync(request);
    }
}
