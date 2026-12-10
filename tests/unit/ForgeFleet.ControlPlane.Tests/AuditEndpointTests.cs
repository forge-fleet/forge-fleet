using System.Globalization;
using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ForgeFleet.Contracts.Audit;
using ForgeFleet.ControlPlane.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// The end-to-end audit trail [LC-08](../../../SPEC.md#202-lifecycle-lc) requires: a refusal is
/// <c>403</c> <em>and</em> a durable row, and an allow that mutates state commits its row with the
/// change. Boots the real host against real PostgreSQL so the middleware, the authorization pipeline,
/// the store, and the read endpoint are the ones under test. SPEC §9.1, §10, §12.3, ADR-0023.
/// </summary>
public sealed class AuditEndpointTests(PostgresFixture fixture)
    : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private const long RunId = 42;

    public async Task InitializeAsync() => await fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    private ControlPlaneFactory FactoryFor(long project, string owner, IReadOnlyList<string>? capabilities = null) =>
        new(fixture.ConnectionString, subject: owner, scoping: ProjectScopingOptions.For(project, owner), capabilities: capabilities);

    private static Task<HttpResponseMessage> PostRunCommandAsync(
        HttpClient client,
        long runId,
        object body,
        string idempotencyKey) =>
        PostRunCommandAsync(client, runId, JsonSerializer.Serialize(body), idempotencyKey);

    private static Task<HttpResponseMessage> PostRunCommandAsync(
        HttpClient client,
        long runId,
        string body,
        string idempotencyKey)
    {
        var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"/v1/agent-runs/{runId.ToString(CultureInfo.InvariantCulture)}/commands")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("Idempotency-Key", idempotencyKey);
        return client.SendAsync(request);
    }

    private static async Task<JsonObject> ReadProblemAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonObject>())!;

    private static async Task<JsonArray> ReadAuditTrailAsync(HttpClient client)
    {
        var response = await client.GetAsync("/v1/audit-events");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var page = await response.Content.ReadFromJsonAsync<JsonObject>();
        return page!["events"]!.AsArray();
    }

    private static async Task<long> CreateProjectAsync(ControlPlaneFactory bootstrap)
    {
        using var client = bootstrap.CreateClient();
        var response = await client.PostAsync(
            "/v1/projects",
            new StringContent(JsonSerializer.Serialize(new { displayName = "project" }), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        var body = await response.Content.ReadFromJsonAsync<JsonObject>();
        return body!["projectId"]!.GetValue<long>();
    }

    [Fact]
    public async Task Refusal_Is403_AndWritesExactlyOneRow_ThatSurvivesTheHandlerThatNeverRan()
    {
        // A token that carries the command capabilities except `budget`. The refusal is the
        // authorization pipeline's, so the handler never runs and there is no work-in-progress to roll
        // back — the row is committed on its own. SPEC §9.1, LC-08.
        using var factory = new ControlPlaneFactory(
            fixture.ConnectionString,
            capabilities: ["steer", "kill", "checkpoint", "finalize"]);
        using var client = factory.CreateClient();
        factory.SeedRun(RunId);

        var response = await PostRunCommandAsync(
            client,
            RunId,
            new { type = "ExtendBudget", expectedRunVersion = 2 },
            "budget-refused");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var problem = await ReadProblemAsync(response);
        Assert.Equal("CapabilityRequired", problem["reason"]!.GetValue<string>());
        Assert.Equal("budget", problem["capability"]!.GetValue<string>());

        // The handler never ran: no command row, and the run did not move.
        await using (var verify = await fixture.CreateDbContextAsync())
        {
            Assert.Empty(await verify.Commands.Where(c => c.RunId == RunId).ToListAsync());
            Assert.Equal(2L, (await verify.AgentRuns.SingleAsync(r => r.RunId == RunId)).Version);
        }

        var events = await ReadAuditTrailAsync(client);
        var row = Assert.Single(events);
        Assert.Equal("Refused", row!["decision"]!.GetValue<string>());
        Assert.Equal(AuditDecisionReason.BudgetCapabilityRequired, row["reason"]!.GetValue<string>());
        Assert.Equal("budget", row["capability"]!.GetValue<string>());
        Assert.Equal(RunId, row["runId"]!.GetValue<long>());
        Assert.Equal(TestAuthHandler.Subject, row["actorId"]!.GetValue<string>());
    }

    [Fact]
    public async Task Allow_IsRecorded_InTheSameTransactionAsTheMutation_WhichIsWhyAFailedMutationLeavesNoRow()
    {
        // The allowance is committed by the store call that performs the mutation, not by a second save
        // after the handler returns. A forced failure of the change therefore rolls the audit row back
        // with it: no row may claim a permission for a change that never landed. LC-08, ADR-0023.
        await using var seed = await fixture.CreateDbContextAsync();
        var projectId = await TestProjects.SeedAsync(seed);
        await SeedRunningRunAsync(seed, projectId);

        var db = new ControlPlaneDbContext(fixture.BuildOptions(new FailingEventSaveInterceptor()));
        var store = new AgentRuns.PostgresAgentRunStore(
            db,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<AgentRuns.PostgresAgentRunStore>.Instance);

        var thrown = await Assert.ThrowsAnyAsync<DbUpdateException>(() => store.SubmitAsync(
            new Contracts.Lifecycle.AgentCommand
            {
                CommandId = 0,
                RunId = 1,
                Sequence = 0,
                Type = Contracts.Lifecycle.AgentCommandType.Steer,
                ActorId = "owner-1",
                IdempotencyKey = "allowed-1",
                ExpectedRunVersion = 2,
                CreatedAt = DateTimeOffset.UtcNow,
                ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5),
                Message = "Use PostgreSQL",
            },
            projectId,
            DateTimeOffset.UtcNow,
            default,
            new ControlPlane.Audit.AuditAllowance("owner-1", "steer")));

        Assert.NotNull(thrown);

        await using var verify = await fixture.CreateDbContextAsync();
        Assert.Empty(await verify.AuditEvents.ToListAsync());
        Assert.Empty(await verify.Commands.ToListAsync());
    }

    [Fact]
    public async Task Allow_CommitsOneRow_WithTheChangeItAuthorized()
    {
        // The positive half of the same rule: a permitted, applied command leaves exactly one Allowed row
        // naming the capability and the run. LC-08.
        await using var seed = await fixture.CreateDbContextAsync();
        var projectId = await TestProjects.SeedAsync(seed);
        await SeedRunningRunAsync(seed, projectId);

        await using var db = await fixture.CreateDbContextAsync();
        var store = new AgentRuns.PostgresAgentRunStore(
            db,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<AgentRuns.PostgresAgentRunStore>.Instance);

        var submission = await store.SubmitAsync(
            new Contracts.Lifecycle.AgentCommand
            {
                CommandId = 0,
                RunId = 1,
                Sequence = 0,
                Type = Contracts.Lifecycle.AgentCommandType.Steer,
                ActorId = "owner-1",
                IdempotencyKey = "allowed-2",
                ExpectedRunVersion = 2,
                CreatedAt = DateTimeOffset.UtcNow,
                ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5),
                Message = "Use PostgreSQL",
            },
            projectId,
            DateTimeOffset.UtcNow,
            default,
            new ControlPlane.Audit.AuditAllowance("owner-1", "steer"));

        Assert.IsType<Contracts.Lifecycle.CommandApplyResult.Applied>(submission.Acceptance?.Result);

        await using var verify = await fixture.CreateDbContextAsync();
        var row = Assert.Single(await verify.AuditEvents.ToListAsync());
        Assert.Equal(AuditDecision.Allowed, row.Decision);
        Assert.Equal(AuditDecisionReason.CapabilityGranted, row.Reason);
        Assert.Equal("steer", row.Capability);
        Assert.Equal(1, row.RunId);
        Assert.Equal(projectId, row.ProjectId);
        Assert.Equal("owner-1", row.ActorId);

        // The event log is unchanged by this: the audit trail is a separate fact from a run's history.
        Assert.Single(await verify.AgentEvents.ToListAsync());
    }

    [Fact]
    public async Task LC08_ManagesAnotherProjectsRun_Is403AndAudited_ThenTheOwnerSucceedsAndIsAudited()
    {
        // Two real projects and two real tokens, which is the whole of LC-08: the PM of project B cannot
        // manage project A's run, learns 403, and the refusal is recorded against B's trail with the
        // run's identity and no run content. The same call with authority succeeds and is recorded too.
        using var bootstrapA = new ControlPlaneFactory(
            fixture.ConnectionString, subject: "owner-a", scoping: ProjectScopingOptions.NoClaim);
        using var bootstrapB = new ControlPlaneFactory(
            fixture.ConnectionString, subject: "owner-b", scoping: ProjectScopingOptions.NoClaim);

        var projectA = await CreateProjectAsync(bootstrapA);
        var projectB = await CreateProjectAsync(bootstrapB);
        Assert.NotEqual(projectA, projectB);

        using var ownerA = FactoryFor(projectA, "owner-a");
        using var clientA = ownerA.CreateClient();
        var runId = await CreateRunningRunAsync(ownerA, clientA);

        // The PM of B carries the ordinary command capabilities but not `kill`, so its attempt to stop
        // A's run is refused by the pipeline before any handler sees it. SPEC §9.1, LC-08.
        using var pmB = FactoryFor(projectB, "owner-b", ["steer", "budget", "checkpoint", "finalize"]);
        using var clientB = pmB.CreateClient();

        var refused = await PostRunCommandAsync(clientB, runId, new { type = "Kill", expectedRunVersion = 2 }, "kill-b");
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);

        // B's trail holds exactly its own refusal: actor, capability, and the target's id only. No task,
        // agent, or payload is exposed — that is the 404-equivalent target the issue asks for.
        var bTrail = await ReadAuditTrailAsync(clientB);
        var refusal = Assert.Single(bTrail);
        Assert.Equal("Refused", refusal!["decision"]!.GetValue<string>());
        Assert.Equal(AuditDecisionReason.KillCapabilityRequired, refusal["reason"]!.GetValue<string>());
        Assert.Equal("kill", refusal["capability"]!.GetValue<string>());
        Assert.Equal(runId, refusal["runId"]!.GetValue<long>());
        Assert.Equal("owner-b", refusal["actorId"]!.GetValue<string>());
        foreach (var forbidden in new[] { "taskId", "agentId", "attemptId", "payload" })
        {
            Assert.False(((JsonObject)refusal).ContainsKey(forbidden), $"The audit row must not expose '{forbidden}'.");
        }

        // The run is untouched: the handler that would have stopped it never ran.
        Assert.Equal(2L, await RunVersionAsync(runId));

        // A's own token holds `kill`, so the same instruction succeeds and writes its own Allowed row.
        var allowed = await PostRunCommandAsync(clientA, runId, new { type = "Kill", expectedRunVersion = 2 }, "kill-a");
        Assert.Equal(HttpStatusCode.Accepted, allowed.StatusCode);

        var aTrail = await ReadAuditTrailAsync(clientA);
        var row = Assert.Single(aTrail);
        Assert.Equal("Allowed", row!["decision"]!.GetValue<string>());
        Assert.Equal(AuditDecisionReason.CapabilityGranted, row["reason"]!.GetValue<string>());
        Assert.Equal("kill", row["capability"]!.GetValue<string>());
        Assert.Equal(runId, row["runId"]!.GetValue<long>());

        // The two trails are separate: B's page never shows A's allow, because the row is filed under the
        // project it belongs to. SPEC §12.3, ADR-0030.
        Assert.Single(await ReadAuditTrailAsync(clientB));
    }

    [Fact]
    public async Task AnAuthorizedCommandToAnotherProjectsRun_Is404_AndUnaudited()
    {
        // The capability decision was `Allowed`, and an Allowed row must accompany a change. A 404 is a
        // scoping answer, not an authorization refusal, so the store returns before any staging and the
        // trail stays empty — the same `capability`-gate-only row this PR does not invent. LC-08, ADR-0030.
        using var bootstrapA = new ControlPlaneFactory(
            fixture.ConnectionString, subject: "owner-a", scoping: ProjectScopingOptions.NoClaim);
        using var bootstrapB = new ControlPlaneFactory(
            fixture.ConnectionString, subject: "owner-b", scoping: ProjectScopingOptions.NoClaim);

        var projectA = await CreateProjectAsync(bootstrapA);
        var projectB = await CreateProjectAsync(bootstrapB);

        using var ownerA = FactoryFor(projectA, "owner-a");
        using var clientA = ownerA.CreateClient();
        var runId = await CreateRunningRunAsync(ownerA, clientA);

        // B holds `kill`, so the capability gate passes and the store's project predicate is what refuses.
        using var ownerB = FactoryFor(projectB, "owner-b");
        using var clientB = ownerB.CreateClient();

        var response = await PostRunCommandAsync(clientB, runId, new { type = "Kill", expectedRunVersion = 2 }, "kill-b");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);

        Assert.Empty(await ReadAuditTrailAsync(clientB));
        Assert.Equal(2L, await RunVersionAsync(runId));
    }

    [Fact]
    public void RefusalWrite_TakesNoCallerToken_SoTheSubjectCannotSuppressItsOwnRow()
    {
        // The one place an audit row could be deleted by the party it records: a caller that drops the
        // connection carries RequestAborted, so a refusal written with that token would be cancellable by
        // its own subject. The method signature is the guard — it takes no CancellationToken at all, and a
        // reintroduced parameter fails here. LC-08.
        var method = typeof(ControlPlane.Audit.IAuthorizationAudit).GetMethod(
            nameof(ControlPlane.Audit.IAuthorizationAudit.RecordRefusalAsync));

        Assert.NotNull(method);
        Assert.DoesNotContain(method.GetParameters(), p => p.ParameterType == typeof(CancellationToken));
    }

    [Fact]
    public async Task Refusal_IsWritten_ThroughTheRecorder_WhenNoHandlerRuns()
    {
        // Drives the recorder directly, exactly as the middleware calls it, so the row is committed on its
        // own with no handler transaction in play. LC-08.
        await using var seed = await fixture.CreateDbContextAsync();
        var projectId = await TestProjects.SeedAsync(seed);

        await using var db = await fixture.CreateDbContextAsync();
        var recorder = new ControlPlane.Audit.PostgresAuthorizationAudit(
            new ControlPlane.Audit.PostgresAuditStore(db),
            new ControlPlane.Projects.PostgresProjectStore(db),
            TimeProvider.System);

        var user = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, TestProjects.OwnerId),
                new Claim("project", projectId.ToString(CultureInfo.InvariantCulture)),
            ],
            "test"));

        await recorder.RecordRefusalAsync(
            user,
            "budget",
            AuditDecisionReason.BudgetCapabilityRequired,
            AuditTarget.ForRun(7));

        await using var verify = await fixture.CreateDbContextAsync();
        var row = Assert.Single(await verify.AuditEvents.ToListAsync());
        Assert.Equal(AuditDecision.Refused, row.Decision);
        Assert.Equal(projectId, row.ProjectId);
        Assert.Equal(TestProjects.OwnerId, row.ActorId);
        Assert.Equal(7, row.RunId);
    }

    [Fact]
    public async Task RefusalFromATokenWithNoProjectClaim_IsRecordedUnderNoProject()
    {
        // A token that names no project still gets its refusal recorded rather than dropped: the row is
        // written with a null ProjectId, because filing it under a claim the caller never made would put
        // one tenant's refusal under another's visibility. Recorded, not yet readable — the read is
        // project-scoped. LC-08, ADR-0030, ADR-0034.
        await using var db = await fixture.CreateDbContextAsync();
        var recorder = new ControlPlane.Audit.PostgresAuthorizationAudit(
            new ControlPlane.Audit.PostgresAuditStore(db),
            new ControlPlane.Projects.PostgresProjectStore(db),
            TimeProvider.System);

        var user = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, TestProjects.OwnerId)],
            "test"));

        await recorder.RecordRefusalAsync(
            user,
            "kill",
            AuditDecisionReason.KillCapabilityRequired,
            AuditTarget.ForRun(9));

        await using var verify = await fixture.CreateDbContextAsync();
        var row = Assert.Single(await verify.AuditEvents.ToListAsync());
        Assert.Equal(AuditDecision.Refused, row.Decision);
        Assert.Null(row.ProjectId);
        Assert.Equal(TestProjects.OwnerId, row.ActorId);
        Assert.Equal(9, row.RunId);
    }

    [Fact]
    public async Task List_IsCursorPaged_AndScopedToTheCallersProject()
    {
        using var factory = new ControlPlaneFactory(fixture.ConnectionString);
        using var client = factory.CreateClient();
        factory.SeedRun(RunId);

        // Three refusals so paging has a boundary to cross; each is a distinct command that the pipeline
        // refuses, so one row is written per request.
        using var denied = new ControlPlaneFactory(
            fixture.ConnectionString,
            capabilities: ["steer"],
            scoping: ProjectScopingOptions.For(factory.ProjectId, TestAuthHandler.Subject));
        using var deniedClient = denied.CreateClient();

        for (var i = 0; i < 3; i++)
        {
            var response = await PostRunCommandAsync(
                deniedClient,
                RunId,
                new { type = "Kill", expectedRunVersion = 2 },
                $"kill-{i.ToString(CultureInfo.InvariantCulture)}");
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        }

        var first = await client.GetAsync("/v1/audit-events?max=2");
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var firstPage = (await first.Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.Equal(2, firstPage["events"]!.AsArray().Count);
        Assert.True(firstPage["hasMore"]!.GetValue<bool>());

        var cursor = firstPage["nextAuditEventId"]!.GetValue<long>();
        var second = await client.GetAsync($"/v1/audit-events?max=2&after={cursor.ToString(CultureInfo.InvariantCulture)}");
        var secondPage = (await second.Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.Single(secondPage["events"]!.AsArray());
        Assert.False(secondPage["hasMore"]!.GetValue<bool>());

        // Newest first, and the two pages do not overlap.
        var ids = firstPage["events"]!.AsArray()
            .Concat(secondPage["events"]!.AsArray())
            .Select(e => e!["auditEventId"]!.GetValue<long>())
            .ToList();
        Assert.Equal(3, ids.Count);
        Assert.Equal(ids.OrderByDescending(id => id), ids);

        // A negative cursor is a caller bug, not "start from the newest". SPEC §16.3.
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/v1/audit-events?after=-1")).StatusCode);
    }

    [Fact]
    public async Task List_Anonymous_Is401()
    {
        using var anonymous = new ControlPlaneFactory(fixture.ConnectionString, authenticated: false);
        using var client = anonymous.CreateClient();

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/v1/audit-events")).StatusCode);
    }

    /// <summary>A Running run at version 2, so a Steer or Kill is acceptable to the applier.</summary>
    private static async Task SeedRunningRunAsync(ControlPlaneDbContext db, long projectId)
    {
        var now = DateTimeOffset.UtcNow;
        var taskId = await TestTasks.SeedAsync(db, projectId);
        var run = new Contracts.Lifecycle.AgentRun
        {
            RunId = 1,
            ProjectId = projectId,
            TaskId = taskId,
            RequirementsRevision = 1,
            RepositoryUrl = "https://github.com/acme/repo.git",
            Branch = "main",
            Instruction = "do the work",
            AgentId = "developer",
            AttemptId = "attempt-1",
            Deadline = now.AddHours(1),
            CreatedAt = now,
        };
        run.AdvanceLeaseEpoch();
        run.TryTransition(Contracts.Lifecycle.AgentRunState.Starting, now);
        run.TryTransition(Contracts.Lifecycle.AgentRunState.Running, now);

        db.AgentRuns.Add(AgentRunRecord.FromDomain(run));
        await db.SaveChangesAsync();
    }

    private async Task<long> RunVersionAsync(long runId)
    {
        await using var db = await fixture.CreateDbContextAsync();
        return (await db.AgentRuns.SingleAsync(r => r.RunId == runId)).Version;
    }

    /// <summary>
    /// Creates a run through the endpoint and moves it to Running, which the kill/steer applier requires.
    /// Nothing executes a run yet, so the state is set through the database; the endpoint stays the real
    /// path for creating it. SPEC §12.3.
    /// </summary>
    private static async Task<long> CreateRunningRunAsync(ControlPlaneFactory factory, HttpClient client)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/agent-runs")
        {
            Content = JsonSerializerContent(new
            {
                taskId = factory.SeedTask(),
                requirementsRevision = Contracts.Tasks.TaskRevision.FirstRevision,
                agentId = "developer",
                attemptId = $"attempt-{Guid.NewGuid():n}",
                durationMinutes = 30,
            }),
        };
        request.Headers.Add("Idempotency-Key", $"key-{Guid.NewGuid():n}");

        var created = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var runId = (await created.Content.ReadFromJsonAsync<JsonObject>())!["runId"]!.GetValue<long>();

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        var stored = await db.AgentRuns.SingleAsync(r => r.RunId == runId);
        stored.State = Contracts.Lifecycle.AgentRunState.Running;
        stored.Version = 2;
        await db.SaveChangesAsync();

        return runId;
    }

    private static StringContent JsonSerializerContent(object body) =>
        new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
}
