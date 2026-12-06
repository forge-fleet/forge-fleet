using System.Net;
using System.Text.Json.Nodes;
using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.ControlPlane.Authorization;
using ForgeFleet.ControlPlane.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// Boots the real host and lists the worker registry through HTTP. The readiness verdict under test is
/// computed at the request's instant from the row and the configured timeout, so the tests move the clock
/// rather than waiting on the wall, and the schema is pinned to prove no verdict is stored.
/// SPEC §12.3, §19, ADR-0025, ADR-0033.
/// </summary>
public sealed class WorkerListEndpointTests(PostgresFixture fixture)
    : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private ControlPlaneFactory _factory = null!;
    private HttpClient _client = null!;

    private static readonly string[] Kubernetes = ["kubernetes"];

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
        _client.GetAsync($"/v1/workers{query}");

    private async Task<JsonArray> ListWorkersAsync(string? query = null)
    {
        var response = await ListAsync(query);
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<JsonObject>();
        return body!["workers"]!.AsArray();
    }

    /// <summary>
    /// Adds a worker row directly, because the list must show workers other than the caller and because a
    /// test needs to choose the heartbeat age without beating the clock per registration. The direct write
    /// is also how a platform <see cref="WorkerState.Unready"/> verdict is reached: nothing in the API sets
    /// it (ADR-0025).
    /// </summary>
    private async Task SeedWorkerAsync(
        string workerId,
        DateTimeOffset lastHeartbeatAt,
        WorkerState state = WorkerState.Ready,
        DateTimeOffset? deregisteredAt = null)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        db.Workers.Add(new WorkerRecord
        {
            WorkerId = workerId,
            RegisteredAt = lastHeartbeatAt.AddHours(-1),
            LastHeartbeatAt = lastHeartbeatAt,
            State = state,
            Capabilities = ["kubernetes"],
            DeregisteredAt = deregisteredAt,
        });
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task List_ReturnsRegisteredWorkers_WithReadinessComputedAtNow()
    {
        await SeedWorkerAsync("worker-a", _factory.Clock.GetUtcNow());
        await SeedWorkerAsync("worker-b", _factory.Clock.GetUtcNow());

        var workers = await ListWorkersAsync();

        Assert.Equal(2, workers.Count);
        // Ordered by the primary key, so the read is an index scan with no sort.
        Assert.Equal("worker-a", workers[0]!["workerId"]!.GetValue<string>());
        Assert.Equal("worker-b", workers[1]!["workerId"]!.GetValue<string>());
        Assert.All(workers, w => Assert.Equal("Ready", w!["readiness"]!.GetValue<string>()));
    }

    [Fact]
    public async Task List_OfAWorkerPastTheHeartbeatTimeout_ReportsHeartbeatExpired_LikeTheClaimRefusal()
    {
        // Registered through the API under the caller's own id, so the claim below is refused for
        // staleness rather than for being unknown.
        await _client.PutAsJsonAsync(
            $"/v1/workers/{TestAuthHandler.Subject}",
            new { capabilities = Kubernetes });

        // Past the 45-second default with no beat: the row is unchanged, but the passage of time makes the
        // verdict HeartbeatExpired. SPEC §19, ADR-0025.
        _factory.Clock.Advance(TimeSpan.FromSeconds(46));

        var workers = await ListWorkersAsync("?readiness=HeartbeatExpired");
        Assert.Single(workers);
        var listed = workers[0]!["readiness"]!.GetValue<string>();

        // The claim refusal is the other reader of the same predicate. Its body names the verdict, and the
        // two must be the same string, or a surface would say a worker is ready while a claim refused it.
        var claim = await _client.PostAsync($"/v1/workers/{TestAuthHandler.Subject}/leases", content: null);
        Assert.Equal(HttpStatusCode.Conflict, claim.StatusCode);
        var problem = await claim.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal(listed, problem!["readiness"]!.GetValue<string>());
    }

    [Fact]
    public async Task List_FiltersByReadiness_AndAnUnknownVerdictIs400()
    {
        await SeedWorkerAsync("worker-ready", _factory.Clock.GetUtcNow());
        await SeedWorkerAsync("worker-draining", _factory.Clock.GetUtcNow(), WorkerState.Draining);

        var ready = await ListWorkersAsync("?readiness=Ready");
        Assert.Equal("worker-ready", Assert.Single(ready)!["workerId"]!.GetValue<string>());

        var draining = await ListWorkersAsync("?readiness=Draining");
        Assert.Equal("worker-draining", Assert.Single(draining)!["workerId"]!.GetValue<string>());

        var unknown = await ListAsync("?readiness=Sleepy");
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
    }

    [Fact]
    public async Task List_WithReadinessNotRegistered_Is400_BecauseNoListedRowCanHoldIt()
    {
        await SeedWorkerAsync("worker-a", _factory.Clock.GetUtcNow());

        // NotRegistered is the absence of a row. Answering an empty page would look like an empty fleet
        // rather than a filter that can never match. SPEC §16.3, ADR-0033.
        var response = await ListAsync("?readiness=NotRegistered");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task List_ExcludesADeregisteredWorker()
    {
        var now = _factory.Clock.GetUtcNow();
        await SeedWorkerAsync("worker-live", now);
        await SeedWorkerAsync("worker-gone", now, deregisteredAt: now);

        var workers = await ListWorkersAsync();

        Assert.Equal("worker-live", Assert.Single(workers)!["workerId"]!.GetValue<string>());
    }

    /// <summary>
    /// The gate is metadata on the endpoint, so `UseAuthorization` refuses before the handler. Checking the
    /// metadata rather than a response is what distinguishes the pipeline from an `if` inside the handler:
    /// an in-handler check leaves this metadata empty, which is the shape this test fails on.
    /// </summary>
    [Fact]
    public void TheEndpoint_CarriesTheWorkersPolicy_SoThePipelineEnforcesIt()
    {
        using var scope = _factory.Services.CreateScope();
        var dataSource = scope.ServiceProvider.GetRequiredService<EndpointDataSource>();

        var endpoint = Assert.Single(
            dataSource.Endpoints.OfType<RouteEndpoint>(),
            e => e.RoutePattern.RawText == "/v1/workers");

        var authorize = Assert.Single(endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>());
        Assert.Equal(ControlPlaneCapabilities.Workers, authorize.Policy);
    }

    [Fact]
    public async Task List_WithoutTheWorkersCapability_Is403()
    {
        await SeedWorkerAsync("worker-a", _factory.Clock.GetUtcNow());

        // A project operator token carries only the command capabilities. The registry is a platform-wide
        // read, so it is refused rather than shown the fleet. ADR-0033.
        using var factory = new ControlPlaneFactory(
            fixture.ConnectionString,
            capabilities: [ControlPlaneCapabilities.Steer]);
        using var client = factory.CreateClient();

        // A filter the handler would reject as an invalid query is supplied so the 403 is the only
        // refusal in play. This is the wire-shape check — reason, capability, status; the proof that the
        // gate runs before the handler is TheEndpoint_CarriesTheWorkersPolicy_SoThePipelineEnforcesIt.
        var response = await client.GetAsync("/v1/workers?readiness=NotRegistered");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal("CapabilityRequired", problem!["reason"]!.GetValue<string>());
        Assert.Equal("workers", problem["capability"]!.GetValue<string>());
    }

    [Fact]
    public async Task List_Anonymous_Is401()
    {
        using var anonymous = new ControlPlaneFactory(fixture.ConnectionString, authenticated: false);
        using var client = anonymous.CreateClient();

        var response = await client.GetAsync("/v1/workers");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task List_AnonymousOutsideDevelopment_Is401_NotA500_BecauseNoSchemeIsRegistered()
    {
        // Production registers no authentication scheme (ADR-0003), so a framework challenge would throw
        // and the request would be a 500 where SPEC §12.3 promises 401. Removing the explicit 401 branch in
        // CapabilityAuthorizationResultHandler fails this test.
        using var production = new ControlPlaneFactory(fixture.ConnectionString, environment: "Production");
        using var client = production.CreateClient();

        var response = await client.GetAsync("/v1/workers");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task TheWorkersTable_HasNoReadinessColumn()
    {
        // The schema is the contract: readiness is a function of the row and the clock, never a stored
        // value a sweeper would have to keep current. A column added by this issue would fail here.
        // SPEC §10, ADR-0033.
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();

        var columns = await db.Database
            .SqlQuery<string>($"SELECT column_name AS \"Value\" FROM information_schema.columns WHERE table_schema = 'control_plane' AND table_name = 'workers'")
            .ToListAsync();

        Assert.Equal(
            ["Capabilities", "DeregisteredAt", "EgressPolicyRevision", "LastHeartbeatAt", "RegisteredAt", "State", "WorkerId"],
            columns.Order(StringComparer.Ordinal));
        Assert.DoesNotContain(columns, c => c.Contains("Readiness", StringComparison.OrdinalIgnoreCase));
    }
}
