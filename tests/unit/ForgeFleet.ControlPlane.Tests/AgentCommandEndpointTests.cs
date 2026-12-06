using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.ControlPlane.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// Each test boots its own host against a real PostgreSQL schema, then seeds its own run, so the
/// expected run version never depends on another test's history.
/// </summary>
public sealed class AgentCommandEndpointTests(PostgresFixture fixture)
    : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private const long RunId = 42;
    private const long FinalizingRunId = 43;
    private const long SeededRunVersion = 2; // Pending -> Starting -> Running

    private ControlPlaneFactory _factory = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        await fixture.ResetAsync();

        _factory = new ControlPlaneFactory(fixture.ConnectionString);
        _client = _factory.CreateClient();

        _factory.SeedRun(RunId);
        _factory.SeedRun(FinalizingRunId, AgentRunState.Finalizing);
    }

    public Task DisposeAsync()
    {
        _client.Dispose();
        _factory.Dispose();
        return Task.CompletedTask;
    }

    private static StringContent Json(object body) =>
        new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

    private Task<HttpResponseMessage> PostCommandAsync(long runId, string? idempotencyKey, object body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/v1/agent-runs/{runId.ToString(CultureInfo.InvariantCulture)}/commands")
        {
            Content = Json(body),
        };

        if (idempotencyKey is not null)
        {
            request.Headers.Add("Idempotency-Key", idempotencyKey);
        }

        return _client.SendAsync(request);
    }

    private static object Steer(long expectedVersion, string idempotencyKey = "key-1") => new
    {
        type = "Steer",
        idempotencyKey,
        expectedRunVersion = expectedVersion,
        message = "Use PostgreSQL instead of SQLite.",
    };

    private static object SteerBodyWithoutKey(long expectedVersion) => new
    {
        type = "Steer",
        expectedRunVersion = expectedVersion,
        message = "Use PostgreSQL instead of SQLite.",
    };

    [Fact]
    public async Task Steer_IsAccepted_With202AndTheContractBody()
    {
        var response = await _client.PostAsync($"/v1/agent-runs/{RunId}/commands", Json(Steer(SeededRunVersion)));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);

        var body = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.NotNull(body);
        Assert.True(body["commandId"]!.GetValue<long>() > 0);
        Assert.Equal(RunId, body["runId"]!.GetValue<long>());
        Assert.Equal("Accepted", body["status"]!.GetValue<string>());
        Assert.True(body["sequence"]!.GetValue<long>() > 0);
    }

    [Fact]
    public async Task StaleExpectedVersion_Is409()
    {
        var response = await _client.PostAsync($"/v1/agent-runs/{RunId}/commands", Json(Steer(0)));

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal("VersionMismatch", problem!["reason"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task NonPositiveGracePeriod_Is400_Not500(int seconds)
    {
        // A zero or negative grace would make the bounded finalization unbounded; the pure contract rejects it
        // deep in the store, so the endpoint must refuse it as the 400 it is before anything is persisted.
        // SPEC §12.3, §16.3, §16.5.
        var response = await _client.PostAsync(
            $"/v1/agent-runs/{RunId}/commands",
            Json(new
            {
                type = "Finalize",
                idempotencyKey = $"finalize-grace-{seconds}",
                expectedRunVersion = SeededRunVersion,
                gracePeriodSeconds = seconds,
            }));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task ExtendBudget_Is403_WhenTheCallerLacksBudgetCapability_AndTheHandlerNeverRuns()
    {
        // A missing capability is an authorization decision, so it is refused 403 by the pipeline rather
        // than 422 by the handler. SPEC §9.1, §12.3, LC-08, ADR-0031 (superseding ADR-0026's 422).
        using var noBudgetFactory = new ControlPlaneFactory(
            fixture.ConnectionString,
            capabilities: [ForgeFleet.ControlPlane.Authorization.ControlPlaneCapabilities.Steer]);
        using var client = noBudgetFactory.CreateClient();

        var response = await client.PostAsync(
            $"/v1/agent-runs/{RunId}/commands",
            Json(new { type = "ExtendBudget", idempotencyKey = "budget-1", expectedRunVersion = SeededRunVersion }));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal("CapabilityRequired", problem!["reason"]!.GetValue<string>());
        Assert.Equal("budget", problem["capability"]!.GetValue<string>());

        // The refusal happened before the handler: nothing was persisted and the run did not move.
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        Assert.Empty(await db.Commands.Where(c => c.RunId == RunId).ToListAsync());
        Assert.Equal(
            SeededRunVersion,
            (await db.AgentRuns.SingleAsync(r => r.RunId == RunId)).Version);
    }

    [Fact]
    public async Task Kill_Is403_WhenTheCallerLacksKillCapability()
    {
        using var noKillFactory = new ControlPlaneFactory(
            fixture.ConnectionString,
            capabilities: [ForgeFleet.ControlPlane.Authorization.ControlPlaneCapabilities.Steer]);
        using var client = noKillFactory.CreateClient();

        var response = await client.PostAsync(
            $"/v1/agent-runs/{RunId}/commands",
            Json(new { type = "Kill", idempotencyKey = "kill-1", expectedRunVersion = SeededRunVersion }));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal("kill", problem!["capability"]!.GetValue<string>());
    }

    [Fact]
    public async Task TokenWithoutAnyCapabilityClaim_Is403_RatherThanAnonymousAccess()
    {
        using var noCapabilitiesFactory = new ControlPlaneFactory(fixture.ConnectionString, capabilities: []);
        using var client = noCapabilitiesFactory.CreateClient();

        var response = await client.PostAsync($"/v1/agent-runs/{RunId}/commands", Json(Steer(SeededRunVersion)));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task CommandTypeWithNoPolicyMapping_Is403_FailsClosed()
    {
        // A command type added to the contract without a policy must not inherit anonymous access. The
        // substitute policy maps nothing, which is the state a missing mapping produces. SPEC §9.1, ADR-0031.
        using var unmappedFactory = new ControlPlaneFactory(
            fixture.ConnectionString,
            commandPolicy: new UnmappedCommandCapabilityPolicy());
        using var client = unmappedFactory.CreateClient();

        var response = await client.PostAsync($"/v1/agent-runs/{RunId}/commands", Json(Steer(SeededRunVersion)));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal("CapabilityPolicyMissing", problem!["reason"]!.GetValue<string>());

        // The refusal is a capability decision, so it leaves the one audit row — read back from the
        // unmapped host so the row it wrote is the one asserted. LC-08, ADR-0034.
        await using (var auditScope = unmappedFactory.Services.CreateAsyncScope())
        {
            var auditDb = auditScope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            var row = Assert.Single(await auditDb.AuditEvents.Where(e => e.RunId == RunId).ToListAsync());
            Assert.Equal(ForgeFleet.Contracts.Audit.AuditDecision.Refused, row.Decision);
            Assert.Equal(ForgeFleet.Contracts.Audit.AuditDecisionReason.CapabilityPolicyMissing, row.Reason);
            Assert.Null(row.Capability);
        }

        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        Assert.Empty(await db.Commands.Where(c => c.RunId == RunId).ToListAsync());
    }

    [Fact]
    public async Task UndefinedCommandType_Is403_NotAStateRejection()
    {
        // An out-of-range enum value is not a command this build can authorize, so it is refused by the
        // pipeline instead of reaching the applier as a state error. SPEC §9.1, §16.3, ADR-0031.
        var response = await _client.PostAsync(
            $"/v1/agent-runs/{RunId}/commands",
            Json(new { type = 9999, idempotencyKey = "bogus-type", expectedRunVersion = SeededRunVersion }));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal("CapabilityPolicyMissing", problem!["reason"]!.GetValue<string>());
    }

    [Fact]
    public async Task BodyWithNoContentLength_IsStillRead_AndAuthorized()
    {
        // A chunked request has ContentLength == null. The middleware must not treat that as "no body"
        // and skip the capability check, nor throw when it reads the stream. A token without `budget`
        // proves the check ran: an unread body would have let ExtendBudget through to the handler.
        // SPEC §9.1, ADR-0031.
        using var noBudgetFactory = new ControlPlaneFactory(
            fixture.ConnectionString,
            capabilities: [ForgeFleet.ControlPlane.Authorization.ControlPlaneCapabilities.Steer]);
        using var client = noBudgetFactory.CreateClient();

        var content = new ChunkedJsonContent(JsonSerializer.Serialize(new
        {
            type = "ExtendBudget",
            expectedRunVersion = SeededRunVersion,
            inputTokenLimit = 1,
            outputTokenLimit = 1,
            requestLimit = 1,
            maxConcurrentRequests = 1,
        }));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/v1/agent-runs/{RunId}/commands")
        {
            Content = content,
        };
        request.Headers.Add("Idempotency-Key", "chunked-key");
        request.Headers.TransferEncodingChunked = true;

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal("CapabilityRequired", problem!["reason"]!.GetValue<string>());
    }

    [Fact]
    public async Task EmptyChunkedBody_Is400_Not500()
    {
        // An empty body with no Content-Length reaches the parser rather than the ContentLength == 0
        // short-circuit; the parse failure must be an ordinary 400, not an unhandled 500. SPEC §16.3.
        var content = new ChunkedJsonContent(string.Empty);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/v1/agent-runs/{RunId}/commands")
        {
            Content = content,
        };
        request.Headers.Add("Idempotency-Key", "empty-chunked");
        request.Headers.TransferEncodingChunked = true;

        var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task BodyThatIsNotJson_IsRefusedByTheEndpoint_Not500()
    {
        // The middleware cannot parse a malformed body, so it leaves the answer to the endpoint, which
        // reports the malformed request as a 400 rather than a 500. SPEC §16.3, ADR-0031.
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/v1/agent-runs/{RunId}/commands")
        {
            Content = new StringContent("{ not json", Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("Idempotency-Key", "malformed-key");

        var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Theory]
    [InlineData("type")]
    [InlineData("Type")]
    [InlineData("TYPE")]
    public async Task DifferentlyCasedTypeKey_IsGated_GateAndHandlerAgree(string key)
    {
        // The endpoint binds case-insensitively, so the gate must too: a `Type` key must not slip past
        // the policy and reach the handler as a Kill. SPEC §9.1, LC-08, ADR-0031.
        using var steerOnlyFactory = new ControlPlaneFactory(
            fixture.ConnectionString,
            capabilities: [ForgeFleet.ControlPlane.Authorization.ControlPlaneCapabilities.Steer]);
        using var client = steerOnlyFactory.CreateClient();

        var body = new Dictionary<string, object>
        {
            [key] = "Kill",
            ["idempotencyKey"] = $"kill-{key}",
            ["expectedRunVersion"] = SeededRunVersion,
        };

        var response = await client.PostAsync($"/v1/agent-runs/{RunId}/commands", Json(body));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal("kill", problem!["capability"]!.GetValue<string>());
    }

    [Fact]
    public async Task DuplicateTypeKey_IsGatedOnWhatTheHandlerBinds()
    {
        // The serializer takes the last duplicate, so the gate must authorize what the handler will
        // actually apply, not the first spelling it happens to see. SPEC §9.1, LC-08, ADR-0031.
        using var steerOnlyFactory = new ControlPlaneFactory(
            fixture.ConnectionString,
            capabilities: [ForgeFleet.ControlPlane.Authorization.ControlPlaneCapabilities.Steer]);
        using var client = steerOnlyFactory.CreateClient();

        var response = await client.PostAsync(
            $"/v1/agent-runs/{RunId}/commands",
            new StringContent(
                "{\"type\":\"Steer\",\"Type\":\"Kill\",\"idempotencyKey\":\"dup\",\"expectedRunVersion\":2}",
                Encoding.UTF8,
                "application/json"));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal("kill", problem!["capability"]!.GetValue<string>());
    }

    [Fact]
    public async Task NullType_Is400_NamingTheMissingField_Not403()
    {
        // A JSON null states no type, so it is the endpoint's 400 rather than an authorization refusal
        // for a capability the caller never needed. SPEC §16.3, ADR-0031.
        var response = await _client.PostAsync(
            $"/v1/agent-runs/{RunId}/commands",
            Json(new { type = (string?)null, idempotencyKey = "null-type", expectedRunVersion = SeededRunVersion }));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Contains("type", problem!["detail"]!.GetValue<string>());
    }

    [Fact]
    public async Task CommandRejectedByAcceptanceRule_Is422()
    {
        // Steering a run that has begun finalizing is refused before any transition. SPEC §9.1.
        var response = await _client.PostAsync(
            $"/v1/agent-runs/{FinalizingRunId}/commands",
            Json(new
            {
                type = "Steer",
                idempotencyKey = "steer-finalizing",
                expectedRunVersion = 3,
                message = "keep going",
            }));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal("NotAcceptableInCurrentState", problem!["reason"]!.GetValue<string>());
    }

    [Fact]
    public async Task AcceptableCommandWithNoLegalEdge_Is409IllegalTransition()
    {
        // Resume is acceptable while Running, but the table has no Running -> Running edge, so
        // acceptance passes and only the closed table can refuse it. SPEC §11.2.
        var response = await _client.PostAsync(
            $"/v1/agent-runs/{RunId}/commands",
            Json(new { type = "Resume", idempotencyKey = "resume-1", expectedRunVersion = SeededRunVersion }));

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal("IllegalTransition", problem!["reason"]!.GetValue<string>());
    }

    [Fact]
    public async Task UnknownRun_Is404()
    {
        var response = await _client.PostAsync($"/v1/agent-runs/987654/commands", Json(Steer(SeededRunVersion)));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task AnonymousCaller_Is401_AndTheRunIsUnchanged()
    {
        using var anonymousFactory = new ControlPlaneFactory(fixture.ConnectionString, authenticated: false);
        using var anonymous = anonymousFactory.CreateClient();

        var response = await anonymous.PostAsync(
            $"/v1/agent-runs/{RunId}/commands",
            Json(Steer(SeededRunVersion)));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);

        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<Persistence.ControlPlaneDbContext>();
        Assert.Equal(
            SeededRunVersion,
            (await db.AgentRuns.SingleAsync(r => r.RunId == RunId)).Version);
    }

    [Fact]
    public async Task ClientSuppliedActorAndSequence_AreRefused_NotSilentlyIgnored()
    {
        var response = await _client.PostAsync(
            $"/v1/agent-runs/{RunId}/commands",
            Json(new
            {
                type = "Steer",
                idempotencyKey = "spoof-1",
                expectedRunVersion = SeededRunVersion,
                actorId = "someone-else",
                sequence = 900,
            }));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Contains("actorId", problem!["detail"]!.GetValue<string>());
    }

    [Fact]
    public async Task MissingIdempotencyKey_Is400()
    {
        var response = await _client.PostAsync(
            $"/v1/agent-runs/{RunId}/commands",
            Json(new { type = "Steer", expectedRunVersion = SeededRunVersion }));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task MissingType_Is400_InsteadOfDefaultingToSteer()
    {
        var response = await _client.PostAsync(
            $"/v1/agent-runs/{RunId}/commands",
            Json(new { idempotencyKey = "no-type", expectedRunVersion = SeededRunVersion }));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task DistinctCommands_GetIncreasingSequences_AndADuplicateDoesNotConsumeOne()
    {
        var first = await _client.PostAsync(
            $"/v1/agent-runs/{RunId}/commands",
            Json(Steer(SeededRunVersion, "seq-a")));
        var firstBody = await first.Content.ReadFromJsonAsync<JsonObject>();
        var firstSequence = firstBody!["sequence"]!.GetValue<long>();

        // Same instruction resent: replayed, so it must keep the first number.
        var replay = await _client.PostAsync(
            $"/v1/agent-runs/{RunId}/commands",
            Json(Steer(SeededRunVersion, "seq-a")));
        var replayBody = await replay.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal(firstSequence, replayBody!["sequence"]!.GetValue<long>());

        // A conflict is not recorded, so it must not consume a number either.
        var conflict = await _client.PostAsync(
            $"/v1/agent-runs/{RunId}/commands",
            Json(Steer(SeededRunVersion + 10, "seq-conflict")));
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);

        // The first Steer was applied, so it advanced the run's version by one.
        var second = await _client.PostAsync(
            $"/v1/agent-runs/{RunId}/commands",
            Json(Steer(SeededRunVersion + 1, "seq-b")));
        Assert.Equal(HttpStatusCode.Accepted, second.StatusCode);
        var secondBody = await second.Content.ReadFromJsonAsync<JsonObject>();

        Assert.Equal(firstSequence + 1, secondBody!["sequence"]!.GetValue<long>());
    }

    [Fact]
    public async Task RetriedCommand_ReturnsTheSameSequence_AndDoesNotAppendASecond()
    {
        var key = $"retry-{Guid.NewGuid():n}";
        var body = Steer(SeededRunVersion, key);

        var first = await _client.PostAsync($"/v1/agent-runs/{RunId}/commands", Json(body));
        var second = await _client.PostAsync($"/v1/agent-runs/{RunId}/commands", Json(body));

        Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, second.StatusCode);

        var firstBody = await first.Content.ReadFromJsonAsync<JsonObject>();
        var secondBody = await second.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal(
            firstBody!["sequence"]!.GetValue<long>(),
            secondBody!["sequence"]!.GetValue<long>());
    }

    [Fact]
    public async Task IdempotencyKeyHeaderAlone_IsAccepted_AndIsIdempotentOnRetry()
    {
        // SPEC §12.3 documents the header and a body without the field. A client written to the
        // spec must not be refused, and a retry under the same header must replay. SPEC §16.4.
        var key = $"header-{Guid.NewGuid():n}";

        var first = await PostCommandAsync(RunId, key, SteerBodyWithoutKey(SeededRunVersion));
        var retry = await PostCommandAsync(RunId, key, SteerBodyWithoutKey(SeededRunVersion));

        Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, retry.StatusCode);

        var firstBody = await first.Content.ReadFromJsonAsync<JsonObject>();
        var retryBody = await retry.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal(
            firstBody!["sequence"]!.GetValue<long>(),
            retryBody!["sequence"]!.GetValue<long>());
        Assert.Equal(
            firstBody["commandId"]!.GetValue<long>(),
            retryBody["commandId"]!.GetValue<long>());

        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        Assert.Single(await db.Commands.Where(c => c.RunId == RunId).ToListAsync());
    }

    [Fact]
    public async Task IdempotencyKeyHeaderAndBodyDisagree_Is400_NotLastOneWins()
    {
        // Silently preferring either value is the substitution SPEC §16.3 forbids.
        var response = await PostCommandAsync(RunId, "header-key", Steer(SeededRunVersion, "body-key"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);

        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        Assert.Empty(await db.Commands.Where(c => c.RunId == RunId).ToListAsync());
    }

    [Fact]
    public async Task IdempotencyKeyHeaderAndBodyAgree_IsAccepted()
    {
        var key = $"agree-{Guid.NewGuid():n}";
        var response = await PostCommandAsync(RunId, key, Steer(SeededRunVersion, key));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
    }

    [Fact]
    public async Task TwoConcurrentCommandsWithDifferentKeys_OneAccepted_One409_OneRowOneEvent()
    {
        // The endpoint must answer the race, not fault: exactly one command applies, the other is a
        // 409 carrying VersionMismatch, and only the winner is persisted. SPEC §12.3, §16.4.
        var bodyA = Steer(SeededRunVersion, $"race-a-{Guid.NewGuid():n}");
        var bodyB = Steer(SeededRunVersion, $"race-b-{Guid.NewGuid():n}");

        var responses = await Task.WhenAll(
            _client.PostAsync($"/v1/agent-runs/{RunId}/commands", Json(bodyA)),
            _client.PostAsync($"/v1/agent-runs/{RunId}/commands", Json(bodyB)));

        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.Accepted);
        var conflict = Assert.Single(responses, r => r.StatusCode == HttpStatusCode.Conflict);
        var problem = await conflict.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal("VersionMismatch", problem!["reason"]!.GetValue<string>());

        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        Assert.Single(await db.Commands.Where(c => c.RunId == RunId).ToListAsync());
        // The run was seeded directly, so its only events are the command's: an accepted command
        // appends exactly one event beside its row. SPEC §16.11.
        Assert.Single(await db.AgentEvents.Where(e => e.RunId == RunId).ToListAsync());
        Assert.Equal(
            SeededRunVersion + 1,
            (await db.AgentRuns.SingleAsync(r => r.RunId == RunId)).Version);
    }
}
