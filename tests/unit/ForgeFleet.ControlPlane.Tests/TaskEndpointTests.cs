using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ForgeFleet.Contracts.Audit;
using ForgeFleet.ControlPlane.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// Task intake and reads end to end: the real host, the authorization pipeline, the store, and real
/// PostgreSQL. The acceptance criteria under test are the HTTP shapes SPEC §11.1 and §12.3 promise —
/// <c>201</c> in <c>Proposed</c> at revision 1, a project-scoped read, a <c>400</c> for an unknown field,
/// and a <c>403</c> that is also an audit row. SPEC §9.1, §11.4, LC-08, ADR-0030, ADR-0031, ADR-0034.
/// </summary>
public sealed class TaskEndpointTests(PostgresFixture fixture)
    : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private const string Owner = "operator-tasks";

    public async Task InitializeAsync() => await fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    private ControlPlaneFactory FactoryFor(long project, IReadOnlyList<string>? capabilities = null) =>
        new(fixture.ConnectionString, subject: Owner, scoping: ProjectScopingOptions.For(project, Owner), capabilities: capabilities);

    private static object Body(
        string instruction = "Add a health endpoint",
        string repositoryUrl = "https://example.test/repo",
        string branch = "main") => new { instruction, repositoryUrl, branch };

    private static StringContent Json(object content) =>
        new(JsonSerializer.Serialize(content), Encoding.UTF8, "application/json");

    private async Task<long> CreateProjectAsync(string owner = Owner)
    {
        using var bootstrap = new ControlPlaneFactory(
            fixture.ConnectionString, subject: owner, scoping: ProjectScopingOptions.NoClaim);
        using var client = bootstrap.CreateClient();

        var response = await client.PostAsync("/v1/projects", Json(new { displayName = "tasks project" }));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        var body = await response.Content.ReadFromJsonAsync<JsonObject>();
        return body!["projectId"]!.GetValue<long>();
    }

    [Fact]
    public async Task Create_returns_201_Proposed_revision_1()
    {
        var projectId = await CreateProjectAsync();
        using var factory = FactoryFor(projectId);
        using var client = factory.CreateClient();

        var response = await client.PostAsync($"/v1/projects/{projectId}/tasks", Json(Body()));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal("Proposed", body!["state"]!.GetValue<string>());
        Assert.Equal(1, body["requirementsRevision"]!.GetValue<long>());
        Assert.Equal("Add a health endpoint", body["instruction"]!.GetValue<string>());
        Assert.True(body["taskId"]!.GetValue<long>() > 0);
    }

    [Fact]
    public async Task Create_refuses_an_unknown_body_field_with_400()
    {
        var projectId = await CreateProjectAsync();
        using var factory = FactoryFor(projectId);
        using var client = factory.CreateClient();

        var response = await client.PostAsync(
            $"/v1/projects/{projectId}/tasks",
            Json(new { instruction = "x", repositoryUrl = "https://example.test/repo", branch = "main", state = "Done" }));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal("UnsupportedField", body!["reason"]!.GetValue<string>());
    }

    [Fact]
    public async Task Create_is_refused_with_403_and_an_audit_row_when_the_capability_is_missing()
    {
        var projectId = await CreateProjectAsync();

        // Every capability except the new one, so the refusal is specifically about `tasks`.
        var withoutTasks = Authorization.ControlPlaneCapabilities.All
            .Where(c => c != Authorization.ControlPlaneCapabilities.Tasks)
            .ToList();

        using var factory = FactoryFor(projectId, withoutTasks);
        using var client = factory.CreateClient();

        var response = await client.PostAsync($"/v1/projects/{projectId}/tasks", Json(Body()));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal("CapabilityRequired", problem!["reason"]!.GetValue<string>());
        Assert.Equal("tasks", problem["capability"]!.GetValue<string>());

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        var refusal = await db.AuditEvents.SingleAsync(e =>
            e.ProjectId == projectId
            && e.Capability == Authorization.ControlPlaneCapabilities.Tasks
            && e.Decision == AuditDecision.Refused);
        Assert.Equal(AuditDecisionReason.TasksCapabilityRequired, refusal.Reason);
    }

    [Fact]
    public async Task Create_refuses_a_blank_instruction_a_control_character_and_an_over_long_instruction()
    {
        var projectId = await CreateProjectAsync();
        using var factory = FactoryFor(projectId);
        using var client = factory.CreateClient();

        var blank = await client.PostAsync(
            $"/v1/projects/{projectId}/tasks", Json(Body(instruction: "   ")));
        Assert.Equal(HttpStatusCode.BadRequest, blank.StatusCode);
        Assert.Equal(
            "RequiredFieldMissing",
            (await blank.Content.ReadFromJsonAsync<JsonObject>())!["reason"]!.GetValue<string>());

        var withNul = await client.PostAsync(
            $"/v1/projects/{projectId}/tasks", Json(Body(instruction: "do it\u0000please")));
        Assert.Equal(HttpStatusCode.BadRequest, withNul.StatusCode);
        Assert.Equal(
            "InvalidCharacter",
            (await withNul.Content.ReadFromJsonAsync<JsonObject>())!["reason"]!.GetValue<string>());

        // One over the product bound: a value no column would reject, so this is the only check that
        // refuses it. SPEC §16.3.
        var tooLong = await client.PostAsync(
            $"/v1/projects/{projectId}/tasks",
            Json(Body(instruction: new string('x', Tasks.TaskTextRules.MaxInstructionLength + 1))));
        Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);
        Assert.Equal(
            "FieldTooLong",
            (await tooLong.Content.ReadFromJsonAsync<JsonObject>())!["reason"]!.GetValue<string>());
    }

    [Fact]
    public async Task Create_refuses_a_missing_repository_url_or_branch()
    {
        var projectId = await CreateProjectAsync();
        using var factory = FactoryFor(projectId);
        using var client = factory.CreateClient();

        var noUrl = await client.PostAsync(
            $"/v1/projects/{projectId}/tasks",
            Json(new { instruction = "x", branch = "main" }));
        Assert.Equal(HttpStatusCode.BadRequest, noUrl.StatusCode);
        Assert.Equal(
            "RequiredFieldMissing",
            (await noUrl.Content.ReadFromJsonAsync<JsonObject>())!["reason"]!.GetValue<string>());

        var noBranch = await client.PostAsync(
            $"/v1/projects/{projectId}/tasks",
            Json(new { instruction = "x", repositoryUrl = "https://example.test/repo" }));
        Assert.Equal(HttpStatusCode.BadRequest, noBranch.StatusCode);

        // A control character on an identifier is refused too — the whole range, not only a NUL — and the
        // detail must not claim the value held a NUL it never had. SPEC §16.3.
        var tabbedBranch = await client.PostAsync(
            $"/v1/projects/{projectId}/tasks", Json(Body(branch: "feat\ture")));
        Assert.Equal(HttpStatusCode.BadRequest, tabbedBranch.StatusCode);
        var tabbedProblem = await tabbedBranch.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal("InvalidCharacter", tabbedProblem!["reason"]!.GetValue<string>());
        Assert.DoesNotContain("NUL", tabbedProblem["detail"]!.GetValue<string>(), StringComparison.Ordinal);

        // An over-long identifier is refused at the edge rather than by the 200-character column.
        var longBranch = await client.PostAsync(
            $"/v1/projects/{projectId}/tasks",
            Json(Body(branch: new string('b', Persistence.ControlPlaneDbContext.MaxIdentifierLength + 1))));
        Assert.Equal(HttpStatusCode.BadRequest, longBranch.StatusCode);
        Assert.Equal(
            "FieldTooLong",
            (await longBranch.Content.ReadFromJsonAsync<JsonObject>())!["reason"]!.GetValue<string>());
    }

    [Fact]
    public async Task Create_without_authentication_is_401()
    {
        var projectId = await CreateProjectAsync();
        using var factory = new ControlPlaneFactory(
            fixture.ConnectionString, authenticated: false, scoping: ProjectScopingOptions.For(projectId, Owner));
        using var client = factory.CreateClient();

        var response = await client.PostAsync($"/v1/projects/{projectId}/tasks", Json(Body()));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Revising_inspecting_and_listing_without_authentication_are_401()
    {
        var projectId = await CreateProjectAsync();
        using var anonymousFactory = new ControlPlaneFactory(
            fixture.ConnectionString, authenticated: false, scoping: ProjectScopingOptions.For(projectId, Owner));
        using var anonymous = anonymousFactory.CreateClient();

        Assert.Equal(
            HttpStatusCode.Unauthorized,
            (await anonymous.PostAsync(
                $"/v1/tasks/1/revisions",
                Json(new { instruction = "x", repositoryUrl = "https://example.test/repo", branch = "main" }))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/v1/tasks/1")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync($"/v1/projects/{projectId}/tasks")).StatusCode);
    }

    [Fact]
    public async Task Inspect_returns_the_task_and_a_task_in_another_project_is_404()
    {
        var projectA = await CreateProjectAsync();
        long taskId;
        using (var factoryA = FactoryFor(projectA))
        using (var clientA = factoryA.CreateClient())
        {
            var created = await clientA.PostAsync($"/v1/projects/{projectA}/tasks", Json(Body()));
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            taskId = (await created.Content.ReadFromJsonAsync<JsonObject>())!["taskId"]!.GetValue<long>();

            var read = await clientA.GetAsync($"/v1/tasks/{taskId}");
            Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        }

        // A second project owned by the same actor: the task is scoped out and answered 404, not 403.
        const string otherOwner = "operator-tasks-b";
        var projectB = await CreateProjectAsync(otherOwner);
        using var factoryB = new ControlPlaneFactory(
            fixture.ConnectionString, subject: otherOwner, scoping: ProjectScopingOptions.For(projectB, otherOwner));
        using var clientB = factoryB.CreateClient();

        var foreign = await clientB.GetAsync($"/v1/tasks/{taskId}");
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
    }

    [Fact]
    public async Task List_is_cursor_paged_and_scoped_to_the_path_project()
    {
        var projectId = await CreateProjectAsync();
        using var factory = FactoryFor(projectId);
        using var client = factory.CreateClient();

        var first = await CreateTaskAsync(client, projectId, "first");
        var second = await CreateTaskAsync(client, projectId, "second");

        var pageResponse = await client.GetAsync($"/v1/projects/{projectId}/tasks?after={second + 1}&max=1");
        Assert.Equal(HttpStatusCode.OK, pageResponse.StatusCode);
        var page = await pageResponse.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Single(page!["tasks"]!.AsArray());
        Assert.Equal(second, page["tasks"]!.AsArray()[0]!["taskId"]!.GetValue<long>());
        // A list row is the summary, not the whole task: it carries the revision number but no instruction.
        Assert.Equal(1, page["tasks"]!.AsArray()[0]!["requirementsRevision"]!.GetValue<long>());
        Assert.False(page["tasks"]!.AsArray()[0]!.AsObject().ContainsKey("instruction"));
        Assert.True(page["hasMore"]!.GetValue<bool>());
        Assert.Equal(second, page["nextTaskId"]!.GetValue<long>());

        var nextResponse = await client.GetAsync(
            $"/v1/projects/{projectId}/tasks?after={page["nextTaskId"]!.GetValue<long>()}&max=5");
        var next = await nextResponse.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Single(next!["tasks"]!.AsArray());
        Assert.Equal(first, next["tasks"]!.AsArray()[0]!["taskId"]!.GetValue<long>());
        Assert.False(next["hasMore"]!.GetValue<bool>());

        // A path project other than the token's is 404, so the route cannot probe which projects exist.
        const string otherOwner = "operator-tasks-b";
        var otherProject = await CreateProjectAsync(otherOwner);
        using var other = new ControlPlaneFactory(
            fixture.ConnectionString, subject: otherOwner, scoping: ProjectScopingOptions.For(otherProject, otherOwner));
        using var otherClient = other.CreateClient();
        Assert.Equal(
            HttpStatusCode.NotFound,
            (await otherClient.GetAsync($"/v1/projects/{projectId}/tasks")).StatusCode);
    }

    [Theory]
    [InlineData("after=0")]
    [InlineData("max=0")]
    [InlineData("max=-1")]
    public async Task List_refuses_a_non_positive_cursor_or_page_size(string query)
    {
        var projectId = await CreateProjectAsync();
        using var factory = FactoryFor(projectId);
        using var client = factory.CreateClient();

        // A zero or negative cursor is a caller bug, not "start at the newest": accepting it would make an
        // off-by-one look like a valid request. SPEC §16.3.
        var response = await client.GetAsync($"/v1/projects/{projectId}/tasks?{query}");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task A_second_revision_is_returned_at_the_next_number_and_leaves_revision_1_alone()
    {
        var projectId = await CreateProjectAsync();
        using var factory = FactoryFor(projectId);
        using var client = factory.CreateClient();
        var taskId = await CreateTaskAsync(client, projectId, "original");

        var revised = await client.PostAsync(
            $"/v1/tasks/{taskId}/revisions",
            Json(new { instruction = "revised", repositoryUrl = "https://example.test/repo", branch = "feature" }));

        Assert.Equal(HttpStatusCode.OK, revised.StatusCode);
        var body = await revised.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal(2, body!["requirementsRevision"]!.GetValue<long>());
        Assert.Equal("revised", body["instruction"]!.GetValue<string>());

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        var revision1 = await db.TaskRevisions.SingleAsync(r =>
            r.TaskId == taskId && r.RequirementsRevision == 1);
        Assert.Equal("original", revision1.Instruction);
    }

    [Fact]
    public async Task Revising_is_refused_with_403_and_an_audit_row_when_the_capability_is_missing()
    {
        var projectId = await CreateProjectAsync();
        long taskId;
        using (var factory = FactoryFor(projectId))
        using (var client = factory.CreateClient())
        {
            taskId = await CreateTaskAsync(client, projectId, "original");
        }

        // A token that can create (it has `tasks`) would still be refused here if the capability were
        // checked only on creation; this token has none at all, so both routes must refuse it.
        var withoutTasks = Authorization.ControlPlaneCapabilities.All
            .Where(c => c != Authorization.ControlPlaneCapabilities.Tasks)
            .ToList();
        using var refusedFactory = FactoryFor(projectId, withoutTasks);
        using var refusedClient = refusedFactory.CreateClient();

        var response = await refusedClient.PostAsync(
            $"/v1/tasks/{taskId}/revisions",
            Json(new { instruction = "revised", repositoryUrl = "https://example.test/repo", branch = "feature" }));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal("tasks", problem!["capability"]!.GetValue<string>());

        using var scope = refusedFactory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        Assert.True(await db.AuditEvents.AnyAsync(e =>
            e.ProjectId == projectId
            && e.Capability == Authorization.ControlPlaneCapabilities.Tasks
            && e.Decision == AuditDecision.Refused));

        // Nothing was written: the task still reads at revision 1.
        using var verifyFactory = FactoryFor(projectId);
        using var verifyClient = verifyFactory.CreateClient();
        var task = await verifyClient.GetFromJsonAsync<JsonObject>($"/v1/tasks/{taskId}");
        Assert.Equal(1, task!["requirementsRevision"]!.GetValue<long>());
    }

    [Fact]
    public async Task A_revision_writes_an_allow_audit_row_in_the_same_commit()
    {
        var projectId = await CreateProjectAsync();
        using var factory = FactoryFor(projectId);
        using var client = factory.CreateClient();
        var taskId = await CreateTaskAsync(client, projectId, "original");

        var revised = await client.PostAsync(
            $"/v1/tasks/{taskId}/revisions",
            Json(new { instruction = "revised", repositoryUrl = "https://example.test/repo", branch = "feature" }));
        Assert.Equal(HttpStatusCode.OK, revised.StatusCode);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        // Two allows: one from create, one from the revision.
        var allows = await db.AuditEvents.CountAsync(e =>
            e.ProjectId == projectId
            && e.Capability == Authorization.ControlPlaneCapabilities.Tasks
            && e.Decision == AuditDecision.Allowed);
        Assert.Equal(2, allows);
    }

    [Fact]
    public async Task The_instruction_is_stored_verbatim_including_surrounding_whitespace()
    {
        var projectId = await CreateProjectAsync();
        using var factory = FactoryFor(projectId);
        using var client = factory.CreateClient();

        const string padded = "  keep\nthis  ";
        var response = await client.PostAsync($"/v1/projects/{projectId}/tasks", Json(Body(instruction: padded)));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        var body = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal(padded, body!["instruction"]!.GetValue<string>());

        // Read the stored row too: the response could echo the request without the column holding it.
        var taskId = body["taskId"]!.GetValue<long>();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        var stored = await db.TaskRevisions.SingleAsync(r => r.TaskId == taskId);
        Assert.Equal(padded, stored.Instruction);
    }

    private static long CreateTaskId(JsonObject body) => body["taskId"]!.GetValue<long>();

    private static async Task<long> CreateTaskAsync(HttpClient client, long projectId, string instruction)
    {
        var response = await client.PostAsync($"/v1/projects/{projectId}/tasks", Json(Body(instruction)));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return CreateTaskId((await response.Content.ReadFromJsonAsync<JsonObject>())!);
    }
}
