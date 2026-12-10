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
/// Drives <c>GET /v1/agent-runs/{runId}/commands</c> through HTTP against real PostgreSQL. The property
/// that matters is that a command is listed before it was ever pulled — no <c>command_deliveries</c> row
/// exists then, so the status must come from the <c>commands</c> row — and that the same command reports
/// <c>Delivered</c> after a pull. A list reading only deliveries would omit the first state entirely.
/// SPEC §12.3, ADR-0030, ADR-0036.
/// </summary>
public sealed class CommandListEndpointTests(PostgresFixture fixture)
    : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private const string WorkerId = TestAuthHandler.Subject;

    private ControlPlaneFactory _factory = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        await fixture.ResetAsync();
        _factory = new ControlPlaneFactory(fixture.ConnectionString);
        _client = _factory.CreateClient();

        // A claim is refused to a worker the platform cannot vouch for, so the worker registers first,
        // exactly as the real Worker does before its first claim. SPEC §19, ADR-0025.
        (await _client.PutAsJsonAsync($"/v1/workers/{WorkerId}", new { })).EnsureSuccessStatusCode();
    }

    public Task DisposeAsync()
    {
        _client.Dispose();
        _factory.Dispose();
        return Task.CompletedTask;
    }

    private Task<HttpResponseMessage> ListAsync(long runId, string? query = null) =>
        _client.GetAsync($"/v1/agent-runs/{runId.ToString(CultureInfo.InvariantCulture)}/commands{query}");

    /// <summary>A pending run, registered worker, claimed lease, and a run moved to Running.</summary>
    private async Task<(long RunId, long LeaseId, long Epoch)> SetupRunAsync()
    {
        var runId = await CreatePendingRunAsync();
        var (leaseId, epoch) = await ClaimAsync();
        await MoveToRunningAsync(runId);
        return (runId, leaseId, epoch);
    }

    private async Task<long> CreatePendingRunAsync()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/agent-runs")
        {
            Content = JsonContent.Create(new
            {
                taskId = _factory.SeedTask(),
                requirementsRevision = Contracts.Tasks.TaskRevision.FirstRevision,
                agentId = "developer",
                attemptId = $"attempt-{Guid.NewGuid():n}",
            }),
        };
        request.Headers.Add("Idempotency-Key", $"create-{Guid.NewGuid():n}");

        var response = await _client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<JsonObject>())!["runId"]!.GetValue<long>();
    }

    private async Task<(long LeaseId, long Epoch)> ClaimAsync()
    {
        var response = await _client.PostAsync($"/v1/workers/{WorkerId}/leases", content: null);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonObject>();
        return (body!["leaseId"]!.GetValue<long>(), body["leaseEpoch"]!.GetValue<long>());
    }

    /// <summary>
    /// Moves the leased run to <c>Running</c> through the database, because nothing executes a run yet.
    /// A steer is only acceptable while <c>Running</c> or <c>Paused</c> (SPEC §9.1).
    /// </summary>
    private async Task MoveToRunningAsync(long runId)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        var record = await db.AgentRuns.SingleAsync(r => r.RunId == runId);
        var run = record.ToDomain();
        Assert.True(run.TryTransition(Contracts.Lifecycle.AgentRunState.Running, DateTimeOffset.UtcNow));
        record.State = run.State;
        record.Version = run.Version;
        record.StartedAt = run.StartedAt;
        await db.SaveChangesAsync();
    }

    /// <summary>Submits a steer against the run's current version and returns its id and sequence.</summary>
    private async Task<(long CommandId, long Sequence)> SubmitSteerAsync(long runId)
    {
        long version;
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            version = await db.AgentRuns.Where(r => r.RunId == runId).Select(r => r.Version).SingleAsync();
        }

        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"/v1/agent-runs/{runId.ToString(CultureInfo.InvariantCulture)}/commands")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new
                {
                    type = "Steer",
                    expectedRunVersion = version,
                    message = "Use PostgreSQL instead of SQLite.",
                    expiresInSeconds = 900,
                }),
                Encoding.UTF8,
                "application/json"),
        };
        request.Headers.Add("Idempotency-Key", $"steer-{Guid.NewGuid():n}");

        var response = await _client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);

        var body = await response.Content.ReadFromJsonAsync<JsonObject>();
        return (body!["commandId"]!.GetValue<long>(), body["sequence"]!.GetValue<long>());
    }

    private Task<HttpResponseMessage> PullAsync(long runId, long leaseId, long epoch, long afterSequence) =>
        _client.GetAsync(
            $"/v1/workers/{WorkerId}/runs/{runId.ToString(CultureInfo.InvariantCulture)}/commands?leaseId={leaseId}&leaseEpoch={epoch}&afterSequence={afterSequence}");

    /// <summary>Reads a JSON object body, failing loudly rather than handing a null onward.</summary>
    private static async Task<JsonObject> ReadObjectAsync(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<JsonObject>()
        ?? throw new InvalidOperationException("Expected a JSON object body.");

    /// <summary>Moves the run to <c>Finalizing</c>, where ordinary steering is refused. SPEC §9.1.</summary>
    private async Task MoveToFinalizingAsync(long runId)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        var record = await db.AgentRuns.SingleAsync(r => r.RunId == runId);
        var run = record.ToDomain();
        Assert.True(run.TryTransition(Contracts.Lifecycle.AgentRunState.Finalizing, DateTimeOffset.UtcNow));
        record.State = run.State;
        record.Version = run.Version;
        await db.SaveChangesAsync();
    }

    private async Task<long> CurrentVersionAsync(long runId)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        return await db.AgentRuns.Where(r => r.RunId == runId).Select(r => r.Version).SingleAsync();
    }

    private static JsonArray CommandsOf(JsonObject page) => page["commands"]!.AsArray();

    [Fact]
    public async Task TheOneCommand_IsAcceptedBeforeAnyPull_ThenDeliveredAfter()
    {
        var (runId, leaseId, epoch) = await SetupRunAsync();
        var (commandId, sequence) = await SubmitSteerAsync(runId);

        // No `command_deliveries` row exists yet: a list that read only deliveries would omit this
        // command, so the status must come from the `commands` row. SPEC §12.3, ADR-0036.
        var before = await ReadObjectAsync(await ListAsync(runId));
        var accepted = Assert.Single(CommandsOf(before));
        Assert.Equal(commandId, accepted!["commandId"]!.GetValue<long>());
        Assert.Equal(sequence, accepted["sequence"]!.GetValue<long>());
        Assert.Equal("Accepted", accepted["deliveryStatus"]!.GetValue<string>());
        // The epoch is absent rather than zero: no delivery row has minted one for this command.
        Assert.False(accepted.AsObject().ContainsKey("leaseEpoch"));

        var pull = await PullAsync(runId, leaseId, epoch, afterSequence: 0);
        Assert.Equal(HttpStatusCode.OK, pull.StatusCode);

        // The same command, after the hand-over, is Delivered and carries the epoch that produced it.
        var after = await ReadObjectAsync(await ListAsync(runId));
        var delivered = Assert.Single(CommandsOf(after));
        Assert.Equal(commandId, delivered!["commandId"]!.GetValue<long>());
        Assert.Equal("Delivered", delivered["deliveryStatus"]!.GetValue<string>());
        Assert.Equal(epoch, delivered["leaseEpoch"]!.GetValue<long>());
    }

    [Fact]
    public async Task List_PagesBySequence_AndEndsWithHasMoreFalse()
    {
        var (runId, _, _) = await SetupRunAsync();
        var first = await SubmitSteerAsync(runId);
        var second = await SubmitSteerAsync(runId);
        var third = await SubmitSteerAsync(runId);

        var pageOne = await ReadObjectAsync(await ListAsync(runId, "?max=2"));
        Assert.Equal(2, CommandsOf(pageOne).Count);
        Assert.Equal(first.CommandId, CommandsOf(pageOne)[0]!["commandId"]!.GetValue<long>());
        Assert.Equal(second.CommandId, CommandsOf(pageOne)[1]!["commandId"]!.GetValue<long>());
        Assert.True(pageOne["hasMore"]!.GetValue<bool>());

        var cursor = pageOne["nextSequence"]!.GetValue<long>();
        Assert.Equal(second.Sequence, cursor);

        var pageTwo = await ReadObjectAsync(await ListAsync(runId, $"?after={cursor}"));
        var tail = Assert.Single(CommandsOf(pageTwo));
        Assert.Equal(third.CommandId, tail!["commandId"]!.GetValue<long>());
        Assert.False(pageTwo["hasMore"]!.GetValue<bool>());
        Assert.Equal(third.Sequence, pageTwo["nextSequence"]!.GetValue<long>());
    }

    [Fact]
    public async Task List_FiltersByTheCurrentDeliveryStatus()
    {
        var (runId, leaseId, epoch) = await SetupRunAsync();
        var first = await SubmitSteerAsync(runId);
        var second = await SubmitSteerAsync(runId);

        // Pulling hands over both commands that already existed. A third is submitted afterwards and no
        // pull covers it, so it is the one command in the Accepted state.
        var pull = await PullAsync(runId, leaseId, epoch, afterSequence: 0);
        Assert.Equal(HttpStatusCode.OK, pull.StatusCode);
        var acceptedOnly = await SubmitSteerAsync(runId);

        var deliveredPage = await ReadObjectAsync(await ListAsync(runId, "?status=Delivered"));
        var deliveredIds = CommandsOf(deliveredPage).Select(c => c!["commandId"]!.GetValue<long>()).ToList();
        Assert.Equal([first.CommandId, second.CommandId], deliveredIds);

        var acceptedPage = await ReadObjectAsync(await ListAsync(runId, "?status=Accepted"));
        var acceptedIds = CommandsOf(acceptedPage).Select(c => c!["commandId"]!.GetValue<long>()).ToList();
        Assert.Equal([acceptedOnly.CommandId], acceptedIds);
    }

    [Fact]
    public async Task List_FiltersBeforeThePageBound_SoAFilteredPageStaysFull()
    {
        var (runId, leaseId, epoch) = await SetupRunAsync();
        await SubmitSteerAsync(runId);
        await SubmitSteerAsync(runId);
        Assert.Equal(HttpStatusCode.OK, (await PullAsync(runId, leaseId, epoch, afterSequence: 0)).StatusCode);
        var acceptedOnly = await SubmitSteerAsync(runId);

        // The first two commands are Delivered and the third is Accepted. Asking for one Accepted command
        // must return it, not an empty page: a filter applied after `max` would bound the unfiltered set
        // first and shorten this page to nothing. SPEC §12.3, ADR-0036.
        var page = await ReadObjectAsync(await ListAsync(runId, "?status=Accepted&max=1"));
        var row = Assert.Single(CommandsOf(page));
        Assert.Equal(acceptedOnly.CommandId, row!["commandId"]!.GetValue<long>());
        Assert.Equal("Accepted", row["deliveryStatus"]!.GetValue<string>());

        // And a Delivered page bounded to one row reports there is more, rather than claiming a short
        // filtered set is everything.
        var capped = await ReadObjectAsync(await ListAsync(runId, "?status=Delivered&max=1"));
        Assert.Single(CommandsOf(capped));
        Assert.True(capped["hasMore"]!.GetValue<bool>());
    }

    [Fact]
    public async Task ACommandRejectedAtSubmit_IsRejectedFromTheListAndTheInspection()
    {
        var (runId, _, _) = await SetupRunAsync();
        var (commandId, sequence) = await SubmitSteerAsync(runId);

        // Move the run past ordinary steering, the way a Finalize would, so the next steer is refused by
        // the acceptance rule. A rejected command is still persisted with a sequence and a Rejected status
        // row, and no delivery row ever exists for it. SPEC §9.1, §12.3.
        await MoveToFinalizingAsync(runId);

        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"/v1/agent-runs/{runId.ToString(CultureInfo.InvariantCulture)}/commands")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new
                {
                    type = "Steer",
                    expectedRunVersion = await CurrentVersionAsync(runId),
                    message = "keep going",
                }),
                Encoding.UTF8,
                "application/json"),
        };
        request.Headers.Add("Idempotency-Key", $"steer-{Guid.NewGuid():n}");

        var rejected = await _client.SendAsync(request);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);

        // The list reports the status the `commands` row was written with, not a blanket `Accepted`: a
        // literal Accepted fallback would be indistinguishable from the correct answer only for commands
        // that were applied at submit time, which this one was not. ADR-0036.
        var page = await ReadObjectAsync(await ListAsync(runId, "?status=Rejected"));
        var rejectedRow = Assert.Single(CommandsOf(page));
        Assert.Equal("Rejected", rejectedRow!["deliveryStatus"]!.GetValue<string>());
        Assert.Equal(sequence + 1, rejectedRow["sequence"]!.GetValue<long>());
        Assert.False(rejectedRow.AsObject().ContainsKey("leaseEpoch"));

        // Inspection must agree with the list for the same command, or a console reading both sees two
        // different answers to one question. ADR-0036.
        var inspected = await ReadObjectAsync(
            await _client.GetAsync(
                $"/v1/agent-runs/{runId.ToString(CultureInfo.InvariantCulture)}/commands/{rejectedRow["commandId"]!.GetValue<long>()}"));
        Assert.Equal("Rejected", inspected["deliveryStatus"]!.GetValue<string>());

        // The first, accepted command is untouched by all of this.
        var acceptedPage = await ReadObjectAsync(await ListAsync(runId, "?status=Accepted"));
        Assert.Equal(commandId, Assert.Single(CommandsOf(acceptedPage))!["commandId"]!.GetValue<long>());
    }

    [Fact]
    public async Task List_Summary_CarriesTheStatusNotTheDeliveryRow()
    {
        var (runId, leaseId, epoch) = await SetupRunAsync();
        await SubmitSteerAsync(runId);
        Assert.Equal(HttpStatusCode.OK, (await PullAsync(runId, leaseId, epoch, afterSequence: 0)).StatusCode);

        var page = await ReadObjectAsync(await ListAsync(runId));
        var row = Assert.IsType<JsonObject>(Assert.Single(CommandsOf(page)));

        // The summary is identity, instruction shape, and the delivery status with its epoch — not the
        // delivery's attempt bookkeeping, result, or error, and not the command's message or actions.
        string[] forbidden =
        [
            "message",
            "actions",
            "deliveryAttempt",
            "deliveredAt",
            "acknowledgedAt",
            "result",
            "errorCode",
            "idempotencyKey",
            "expectedRunVersion",
        ];

        foreach (var field in forbidden)
        {
            Assert.False(row.ContainsKey(field), $"the summary must not carry '{field}'");
        }

        Assert.True(row.ContainsKey("deliveryStatus"));
        Assert.True(row.ContainsKey("leaseEpoch"));
        Assert.True(row.ContainsKey("type"));
        Assert.True(row.ContainsKey("mode"));
    }

    [Fact]
    public async Task List_OfAnotherProjectsRun_Is404()
    {
        // The run really exists in project A; a token bound to project B is told it does not. A
        // nonexistent id would prove nothing, because a scoped and an unscoped read both 404. ADR-0030.
        using var bootstrapA = new ControlPlaneFactory(
            fixture.ConnectionString, subject: "owner-a", scoping: ProjectScopingOptions.NoClaim);
        using var bootstrapB = new ControlPlaneFactory(
            fixture.ConnectionString, subject: "owner-b", scoping: ProjectScopingOptions.NoClaim);
        using var bootstrapAClient = bootstrapA.CreateClient();
        using var bootstrapBClient = bootstrapB.CreateClient();

        var projectA = await CreateProjectAsync(bootstrapAClient);
        var projectB = await CreateProjectAsync(bootstrapBClient);

        using var ownerA = new ControlPlaneFactory(
            fixture.ConnectionString, subject: "owner-a", scoping: ProjectScopingOptions.For(projectA, "owner-a"));
        using var clientA = ownerA.CreateClient();
        using var ownerB = new ControlPlaneFactory(
            fixture.ConnectionString, subject: "owner-b", scoping: ProjectScopingOptions.For(projectB, "owner-b"));
        using var clientB = ownerB.CreateClient();

        // A run really exists in project A, created through the endpoint under A's own token.
        var runId = await CreateRunAsync(clientA, projectA);

        Assert.Equal(
            HttpStatusCode.OK,
            (await clientA.GetAsync($"/v1/agent-runs/{runId.ToString(CultureInfo.InvariantCulture)}/commands")).StatusCode);
        Assert.Equal(
            HttpStatusCode.NotFound,
            (await clientB.GetAsync($"/v1/agent-runs/{runId.ToString(CultureInfo.InvariantCulture)}/commands")).StatusCode);
    }

    [Fact]
    public async Task List_OfAnUnknownRun_Is404()
    {
        var response = await ListAsync(987_654);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task List_RequiresAnAuthenticatedOperator()
    {
        var (runId, _, _) = await SetupRunAsync();

        using var anonymous = new ControlPlaneFactory(fixture.ConnectionString, authenticated: false);
        using var client = anonymous.CreateClient();

        var response = await client.GetAsync($"/v1/agent-runs/{runId.ToString(CultureInfo.InvariantCulture)}/commands");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task List_UnknownStatus_Is400_RatherThanIgnored()
    {
        var (runId, _, _) = await SetupRunAsync();
        await SubmitSteerAsync(runId);

        // Ignoring an unknown filter would return every command while the caller believes it filtered.
        // SPEC §16.3.
        var response = await ListAsync(runId, "?status=NotAStatus");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task List_OfARunWithNoCommands_IsAnEmptyPage()
    {
        var (runId, _, _) = await SetupRunAsync();

        var response = await ListAsync(runId);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var page = await ReadObjectAsync(response);
        Assert.Empty(CommandsOf(page));
        Assert.False(page["hasMore"]!.GetValue<bool>());
        Assert.Equal(0, page["nextSequence"]!.GetValue<long>());
    }

    private static async Task<long> CreateProjectAsync(HttpClient client)
    {
        var response = await client.PostAsync(
            "/v1/projects",
            new StringContent(JsonSerializer.Serialize(new { displayName = "project" }), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonObject>())!["projectId"]!.GetValue<long>();
    }

    private static async Task<long> CreateRunAsync(HttpClient client, long projectId)
    {
        var taskResponse = await client.PostAsync(
            $"/v1/projects/{projectId.ToString(CultureInfo.InvariantCulture)}/tasks",
            JsonContent.Create(new
            {
                instruction = "do the work",
                repositoryUrl = TestTasks.RepositoryUrl,
                branch = TestTasks.Branch,
            }));
        taskResponse.EnsureSuccessStatusCode();
        var taskId = (await taskResponse.Content.ReadFromJsonAsync<JsonObject>())!["taskId"]!.GetValue<long>();

        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/agent-runs")
        {
            Content = JsonContent.Create(new
            {
                taskId,
                requirementsRevision = Contracts.Tasks.TaskRevision.FirstRevision,
                agentId = "developer",
                attemptId = $"attempt-{Guid.NewGuid():n}",
            }),
        };
        request.Headers.Add("Idempotency-Key", $"create-{Guid.NewGuid():n}");

        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonObject>())!["runId"]!.GetValue<long>();
    }
}
