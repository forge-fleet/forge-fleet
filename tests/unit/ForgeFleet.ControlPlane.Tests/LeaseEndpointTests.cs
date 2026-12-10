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
/// Drives the worker lease API through HTTP against real PostgreSQL, so the paths a worker actually
/// calls are the ones under test. Runs are created through the run endpoint rather than seeded, so a
/// claim is proven against a run the platform itself accepted. SPEC §11.3, §20.1.
/// </summary>
public sealed class LeaseEndpointTests(PostgresFixture fixture)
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
        await RegisterWorkerAsync();
    }

    /// <summary>
    /// Registers the worker before every claim: a claim from a worker the platform does not know is
    /// refused, so the lease surface is exercised as a registered worker actually uses it.
    /// SPEC §19, ADR-0025.
    /// </summary>
    private async Task RegisterWorkerAsync()
    {
        var response = await _client.PutAsJsonAsync(
            $"/v1/workers/{WorkerId}",
            new { capabilities = Array.Empty<string>() });
        response.EnsureSuccessStatusCode();
    }

    public Task DisposeAsync()
    {
        _client.Dispose();
        _factory.Dispose();
        return Task.CompletedTask;
    }

    private Task<HttpResponseMessage> ClaimAsync(string? workerId = null) =>
        _client.PostAsync($"/v1/workers/{workerId ?? WorkerId}/leases", content: null);

    private Task<HttpResponseMessage> HeartbeatAsync(long leaseId, object body, string? workerId = null) =>
        _client.PostAsync(
            $"/v1/workers/{workerId ?? WorkerId}/leases/{leaseId}/heartbeat",
            new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"));

    private Task<HttpResponseMessage> ReleaseAsync(long leaseId, long epoch, string? workerId = null) =>
        _client.DeleteAsync($"/v1/workers/{workerId ?? WorkerId}/leases/{leaseId}?leaseEpoch={epoch}");

    private async Task CreatePendingRunAsync()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/agent-runs")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new
                {
                    taskId = _factory.SeedTask(),
                    requirementsRevision = Contracts.Tasks.TaskRevision.FirstRevision,
                    agentId = "developer",
                    attemptId = $"attempt-{Guid.NewGuid():n}",
                }),
                Encoding.UTF8,
                "application/json"),
        };
        request.Headers.Add("Idempotency-Key", $"key-{Guid.NewGuid():n}");

        (await _client.SendAsync(request)).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Claim_Returns201_WithTheFencingEpoch_AndMovesTheRunToStarting()
    {
        await CreatePendingRunAsync();

        var response = await ClaimAsync();

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        var body = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.NotNull(body);
        var leaseId = body["leaseId"]!.GetValue<long>();
        Assert.True(leaseId > 0);
        Assert.Equal(1, body["leaseEpoch"]!.GetValue<long>());
        Assert.Equal(WorkerId, body["workerId"]!.GetValue<string>());

        // The claimant receives the run's snapshot, not a task id it would have to look up and might read a
        // newer revision from. SPEC §11.1, §16.6.
        Assert.Equal(TestTasks.RepositoryUrl, body["repositoryUrl"]!.GetValue<string>());
        Assert.Equal(TestTasks.Branch, body["branch"]!.GetValue<string>());
        Assert.Equal(TestTasks.Instruction, body["instruction"]!.GetValue<string>());
        Assert.Equal(Contracts.Tasks.TaskRevision.FirstRevision, body["requirementsRevision"]!.GetValue<long>());
        Assert.Equal($"/v1/workers/{WorkerId}/leases/{leaseId}", response.Headers.Location!.ToString());

        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        var run = await db.AgentRuns.SingleAsync();
        Assert.Equal(Contracts.Lifecycle.AgentRunState.Starting, run.State);
        Assert.Equal(1, run.LeaseEpoch);
        Assert.Equal(1, run.Version);
    }

    [Fact]
    public async Task Claim_WithNothingPending_Is204()
    {
        var response = await ClaimAsync();

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    [Fact]
    public async Task Heartbeat_FromTheOwner_Is200_AndExtendsTheExpiry()
    {
        await CreatePendingRunAsync();
        var claim = await (await ClaimAsync()).Content.ReadFromJsonAsync<JsonObject>();
        var leaseId = claim!["leaseId"]!.GetValue<long>();
        var epoch = claim["leaseEpoch"]!.GetValue<long>();
        var originalExpiry = claim["expiresAt"]!.GetValue<DateTimeOffset>();

        var response = await HeartbeatAsync(leaseId, new { leaseEpoch = epoch });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.True(body!["expiresAt"]!.GetValue<DateTimeOffset>() >= originalExpiry);
        Assert.Equal(epoch, body["leaseEpoch"]!.GetValue<long>());
    }

    [Fact]
    public async Task Heartbeat_WithAStaleEpoch_Is409_WithTheFencingReason()
    {
        await CreatePendingRunAsync();
        var claim = await (await ClaimAsync()).Content.ReadFromJsonAsync<JsonObject>();
        var leaseId = claim!["leaseId"]!.GetValue<long>();

        var response = await HeartbeatAsync(leaseId, new { leaseEpoch = 99 });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal("StaleEpoch", problem!["reason"]!.GetValue<string>());
    }

    [Fact]
    public async Task Heartbeat_FromAnotherWorkerIdentity_Is403()
    {
        await CreatePendingRunAsync();
        var claim = await (await ClaimAsync()).Content.ReadFromJsonAsync<JsonObject>();
        var leaseId = claim!["leaseId"]!.GetValue<long>();

        // The token's subject is the only worker this caller may act as; naming another worker on a
        // path is refused rather than silently substituted. SPEC §9.1.
        var response = await HeartbeatAsync(leaseId, new { leaseEpoch = 1 }, workerId: "worker-other");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Heartbeat_WithoutAnEpoch_Is400_RatherThanDefaultingToZero()
    {
        await CreatePendingRunAsync();
        var claim = await (await ClaimAsync()).Content.ReadFromJsonAsync<JsonObject>();
        var leaseId = claim!["leaseId"]!.GetValue<long>();

        var response = await HeartbeatAsync(leaseId, new { expiresAt = "2026-12-01T00:00:00Z" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Release_Is204_AndMakesTheRunClaimableAtOnce()
    {
        await CreatePendingRunAsync();
        var claim = await (await ClaimAsync()).Content.ReadFromJsonAsync<JsonObject>();
        var leaseId = claim!["leaseId"]!.GetValue<long>();
        var epoch = claim["leaseEpoch"]!.GetValue<long>();

        var release = await ReleaseAsync(leaseId, epoch);
        Assert.Equal(HttpStatusCode.NoContent, release.StatusCode);

        var reclaim = await ClaimAsync();
        Assert.Equal(HttpStatusCode.Created, reclaim.StatusCode);
        var body = await reclaim.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal(epoch + 1, body!["leaseEpoch"]!.GetValue<long>());
    }

    [Fact]
    public async Task Release_WithoutTheEpoch_Is400()
    {
        await CreatePendingRunAsync();
        var claim = await (await ClaimAsync()).Content.ReadFromJsonAsync<JsonObject>();
        var leaseId = claim!["leaseId"]!.GetValue<long>();

        var response = await _client.DeleteAsync($"/v1/workers/{WorkerId}/leases/{leaseId}");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Claim_AfterDeregistering_Is409()
    {
        await CreatePendingRunAsync();

        var unregister = await _client.DeleteAsync($"/v1/workers/{WorkerId}");
        Assert.Equal(HttpStatusCode.NoContent, unregister.StatusCode);

        var response = await ClaimAsync();

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal("WorkerNotRegistered", problem!["reason"]!.GetValue<string>());
        Assert.Equal("NotRegistered", problem["readiness"]!.GetValue<string>());
    }

    [Fact]
    public async Task Claim_FromADrainingWorker_Is409()
    {
        await CreatePendingRunAsync();
        await _client.PutAsJsonAsync($"/v1/workers/{WorkerId}", new { state = "Draining" });

        var response = await ClaimAsync();

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal("WorkerNotReady", problem!["reason"]!.GetValue<string>());
        Assert.Equal("Draining", problem["readiness"]!.GetValue<string>());
    }

    [Fact]
    public async Task Claim_RequiresAnAuthenticatedWorker()
    {
        using var anonymous = new ControlPlaneFactory(fixture.ConnectionString, authenticated: false);
        using var client = anonymous.CreateClient();

        var response = await client.PostAsync($"/v1/workers/{WorkerId}/leases", content: null);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }
}
