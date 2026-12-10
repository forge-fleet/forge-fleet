using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using ForgeFleet.ControlPlane.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// Drives the worker registration surface through HTTP against real PostgreSQL: register or refresh,
/// heartbeat, deregister, and the claim gate that refuses a worker the platform cannot vouch for. The
/// path a worker actually calls is the one under test, and the readiness verdict comes from the
/// database rather than from process memory. SPEC §10, §19, ADR-0025.
/// </summary>
public sealed class WorkerEndpointTests(PostgresFixture fixture)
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
    }

    public Task DisposeAsync()
    {
        _client.Dispose();
        _factory.Dispose();
        return Task.CompletedTask;
    }

    /// <summary>Puts one pending run in the queue, so a refused claim is refused for readiness, not emptiness.</summary>
    private Task CreatePendingRunAsync() => CreatePendingRunViaAsync(_client, _factory.SeedTask());

    private static async Task CreatePendingRunViaAsync(HttpClient client, long taskId)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/agent-runs")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new
                {
                    taskId,
                    requirementsRevision = Contracts.Tasks.TaskRevision.FirstRevision,
                    agentId = "developer",
                    attemptId = $"attempt-{Guid.NewGuid():n}",
                }),
                System.Text.Encoding.UTF8,
                "application/json"),
        };
        request.Headers.Add("Idempotency-Key", $"key-{Guid.NewGuid():n}");
        (await client.SendAsync(request)).EnsureSuccessStatusCode();
    }

    private static readonly string[] Kubernetes = ["kubernetes"];

    private static readonly string[] BadCapability = ["bad\u0000cap"];

    private static readonly string[] OverLongCapability = [new string('c', ControlPlaneDbContext.MaxIdentifierLength + 1)];

    private static readonly string[] BlankCapability = ["kubernetes", " "];

    private Task<HttpResponseMessage> RegisterAsync(object? body = null, string? workerId = null) =>
        _client.PutAsJsonAsync($"/v1/workers/{workerId ?? WorkerId}", body ?? new { capabilities = Kubernetes });

    private Task<HttpResponseMessage> HeartbeatAsync(string? workerId = null) =>
        _client.PostAsync($"/v1/workers/{workerId ?? WorkerId}/heartbeat", content: null);

    private Task<HttpResponseMessage> ClaimAsync() =>
        _client.PostAsync($"/v1/workers/{WorkerId}/leases", content: null);

    [Fact]
    public async Task Register_Is201First_Then200WhenItRefreshes()
    {
        var first = await RegisterAsync();
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal($"/v1/workers/{WorkerId}", first.Headers.Location!.ToString());

        var body = await first.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal(WorkerId, body!["workerId"]!.GetValue<string>());
        Assert.Equal("Ready", body["state"]!.GetValue<string>());
        Assert.Equal(["kubernetes"], body["capabilities"]!.AsArray().Select(c => c!.GetValue<string>()));

        // A restart refreshes the same row: the identity is the id, so a second registration is not a
        // second worker. SPEC §10, ADR-0025.
        var second = await RegisterAsync();
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);

        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        Assert.Equal(1, await db.Workers.CountAsync());
    }

    [Fact]
    public async Task Register_ForAnotherWorkerIdentity_Is403()
    {
        var response = await RegisterAsync(workerId: "worker-other");

        // The path id must be the token's subject; otherwise a worker could register under another's
        // name and the readiness gate would be about the wrong party. SPEC §9.1, SEC-06.
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Register_AsUnready_Is400_BecauseThatIsThePlatformsVerdict()
    {
        var response = await RegisterAsync(new { state = "Unready" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal("UnsupportedState", problem!["reason"]!.GetValue<string>());
    }

    [Fact]
    public async Task Register_WithAnUnknownField_Is400_RatherThanIgnoringIt()
    {
        var response = await RegisterAsync(new { state = "Ready", workerId = "someone-else" });

        // A worker id in the body is refused rather than read: the path and the token decide identity.
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal("InvalidRequest", problem!["reason"]!.GetValue<string>());
    }

    [Fact]
    public async Task Heartbeat_ForAnUnregisteredWorker_Is404_AndDoesNotCreateARow()
    {
        var response = await HeartbeatAsync();

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal("WorkerNotRegistered", problem!["reason"]!.GetValue<string>());

        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        Assert.Empty(await db.Workers.ToListAsync());
    }

    [Fact]
    public async Task Heartbeat_ReturnsTheStateThePlatformAssigns()
    {
        await RegisterAsync(new { state = "Draining" });

        var response = await HeartbeatAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal("Draining", body!["state"]!.GetValue<string>());
    }

    [Fact]
    public async Task Deregister_Is204_AndIsIdempotent()
    {
        await RegisterAsync();

        var first = await _client.DeleteAsync($"/v1/workers/{WorkerId}");
        var second = await _client.DeleteAsync($"/v1/workers/{WorkerId}");

        Assert.Equal(HttpStatusCode.NoContent, first.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, second.StatusCode);
    }

    [Fact]
    public async Task RegisterThenClaim_GrantsTheLease()
    {
        await RegisterAsync();
        await CreatePendingRunAsync();

        var response = await ClaimAsync();

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    [Fact]
    public async Task Claim_BeforeRegistering_Is409_WithTheNotRegisteredReason()
    {
        await CreatePendingRunAsync();

        var response = await ClaimAsync();

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal("WorkerNotRegistered", problem!["reason"]!.GetValue<string>());
        Assert.Equal("NotRegistered", problem["readiness"]!.GetValue<string>());
    }

    [Fact]
    public async Task Claim_AfterTheHeartbeatTimeout_Is409_WithHeartbeatExpired()
    {
        await RegisterAsync();
        await CreatePendingRunAsync();

        // Past the 45-second default timeout with no beat: the worker may be gone, so it is refused
        // rather than served. SPEC §19, ADR-0025.
        _factory.Clock.Advance(TimeSpan.FromSeconds(46));

        var response = await ClaimAsync();

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal("WorkerNotReady", problem!["reason"]!.GetValue<string>());
        Assert.Equal("HeartbeatExpired", problem["readiness"]!.GetValue<string>());
    }

    [Fact]
    public async Task Claim_AfterDraining_Is409_UntilReRegisteredReady()
    {
        await RegisterAsync();
        await CreatePendingRunAsync();
        await RegisterAsync(new { state = "Draining" });

        Assert.Equal(HttpStatusCode.Conflict, (await ClaimAsync()).StatusCode);

        // Only a fresh Ready registration clears it; a heartbeat does not.
        await HeartbeatAsync();
        Assert.Equal(HttpStatusCode.Conflict, (await ClaimAsync()).StatusCode);

        await RegisterAsync(new { state = "Ready" });
        Assert.Equal(HttpStatusCode.Created, (await ClaimAsync()).StatusCode);
    }

    [Fact]
    public async Task Register_WithAControlCharacterInACapability_Is400_WithInvalidCharacter()
    {
        // A capability is a text[] element, so a NUL is the same 22021 the identifier rule refuses —
        // and would otherwise surface as a 500 from the insert. SPEC §16.3.
        var response = await RegisterAsync(new { capabilities = BadCapability });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal("InvalidCharacter", problem!["reason"]!.GetValue<string>());
    }

    [Fact]
    public async Task Register_WithAnOverLongCapability_Is400_WithFieldTooLong()
    {
        var response = await RegisterAsync(new { capabilities = OverLongCapability });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal("FieldTooLong", problem!["reason"]!.GetValue<string>());
    }

    [Fact]
    public async Task Register_WithABlankCapability_Is400()
    {
        var response = await RegisterAsync(new { capabilities = BlankCapability });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Claim_FromAnUnreadyWorker_Is409()
    {
        await CreatePendingRunAsync();

        // Nothing in the API sets Unready yet — it is the platform's verdict and only a future
        // reconciler will write it — so the row is seeded directly to exercise the gate's Unready arm
        // rather than leave it unreachable and untested. SPEC §19, ADR-0025.
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            var now = DateTimeOffset.UtcNow;
            db.Workers.Add(new WorkerRecord
            {
                WorkerId = WorkerId,
                RegisteredAt = now,
                LastHeartbeatAt = now,
                State = Contracts.Lifecycle.WorkerState.Unready,
                Capabilities = [],
            });
            await db.SaveChangesAsync();
        }

        var response = await ClaimAsync();

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal("WorkerNotReady", problem!["reason"]!.GetValue<string>());
        Assert.Equal("Unready", problem["readiness"]!.GetValue<string>());
    }

    [Fact]
    public async Task Register_CannotClearAStoredUnreadyVerdict()
    {
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            var now = DateTimeOffset.UtcNow;
            db.Workers.Add(new WorkerRecord
            {
                WorkerId = WorkerId,
                RegisteredAt = now,
                LastHeartbeatAt = now,
                State = Contracts.Lifecycle.WorkerState.Unready,
                Capabilities = [],
            });
            await db.SaveChangesAsync();
        }

        var response = await RegisterAsync(new { state = "Ready" });

        // A worker's registration is accepted but the platform keeps its verdict: otherwise the party
        // the gate refused could lift the gate with one ordinary request. ADR-0025.
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal("Unready", body!["state"]!.GetValue<string>());
    }

    [Fact]
    public async Task Register_WithAPaddedSubjectAndPath_Is400_BecauseTheIdIsTheIdentity()
    {
        // The padded subject and the padded path are the same string, so identity passes; the id is then
        // refused as non-canonical. Storing its trimmed form instead would write the row "w" that this
        // caller's own claims — which read the raw " w " — could never find, and would make "w" and
        // " w " two identities over one row. SPEC §9.1, ADR-0025.
        var padded = $" {TestAuthHandler.Subject} ";
        using var factory = new ControlPlaneFactory(fixture.ConnectionString, subject: padded);
        using var client = factory.CreateClient();

        var response = await client.PutAsJsonAsync($"/v1/workers/{Uri.EscapeDataString(padded)}", new { });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal("NonCanonicalWorkerId", problem!["reason"]!.GetValue<string>());

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        Assert.Empty(await db.Workers.ToListAsync());
    }

    [Fact]
    public async Task Claim_WithAPaddedSubjectAndPath_Is400_NotAConfusing409()
    {
        // The same string on subject and path so identity passes; the id is then refused as
        // non-canonical rather than reading readiness for " w " and answering 409 NotRegistered.
        var padded = $" {TestAuthHandler.Subject} ";
        using var factory = new ControlPlaneFactory(fixture.ConnectionString, subject: padded);
        using var client = factory.CreateClient();
        await CreatePendingRunViaAsync(client, factory.SeedTask());

        var response = await client.PostAsync($"/v1/workers/{Uri.EscapeDataString(padded)}/leases", content: null);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal("NonCanonicalWorkerId", problem!["reason"]!.GetValue<string>());
    }

    [Fact]
    public async Task DeregisterThenRegister_CannotLiftAStoredUnreadyVerdict()
    {
        // The full worker-driven path: DELETE then PUT. A graceful stop deregisters and the next start
        // registers, so if the cycle reset the state the refused party would lift the gate on restart.
        // SPEC §19, ADR-0025.
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            var now = DateTimeOffset.UtcNow;
            db.Workers.Add(new WorkerRecord
            {
                WorkerId = WorkerId,
                RegisteredAt = now,
                LastHeartbeatAt = now,
                State = Contracts.Lifecycle.WorkerState.Unready,
                Capabilities = [],
            });
            await db.SaveChangesAsync();
        }

        var unregister = await _client.DeleteAsync($"/v1/workers/{WorkerId}");
        Assert.Equal(HttpStatusCode.NoContent, unregister.StatusCode);

        var register = await RegisterAsync(new { state = "Ready" });

        Assert.Equal(HttpStatusCode.Created, register.StatusCode);
        var body = await register.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal("Unready", body!["state"]!.GetValue<string>());
    }

    [Fact]
    public async Task Register_WithAnOverLongWorkerId_Is400_WithFieldTooLong()
    {
        // The id is the primary key of a varchar(200) column, so a value past it is a bad request, not
        // an unhandled 500 from the insert. The path id must equal the token subject, so the factory
        // authenticates as that same long id rather than the endpoint answering 403 first.
        // SPEC §12.3, §16.3.
        var overLong = new string('w', 201);
        using var factory = new ControlPlaneFactory(fixture.ConnectionString, subject: overLong);
        using var client = factory.CreateClient();

        var response = await client.PutAsJsonAsync($"/v1/workers/{overLong}", new { });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal("FieldTooLong", problem!["reason"]!.GetValue<string>());
    }

    [Fact]
    public async Task Register_RequiresAnAuthenticatedWorker()
    {
        using var anonymous = new ControlPlaneFactory(fixture.ConnectionString, authenticated: false);
        using var client = anonymous.CreateClient();

        var response = await client.PutAsJsonAsync($"/v1/workers/{WorkerId}", new { });

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }
}
