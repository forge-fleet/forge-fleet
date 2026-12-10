using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.ControlPlane.Persistence;
using ForgeFleet.ControlPlane.Reconciliation;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// The acceptance path issue #34 names: a Supervisor claims a run, starts its adapter, reports running, and inspection
/// shows <c>Running</c>; once the run's deadline passes the reconciler ends it and it reaches <c>Finished</c>. The
/// second half is the point — the report is what lets a run leave <c>Running</c> again, so a new way to get stuck would
/// fail here. SPEC §11.2, §16.5, LC-09.
/// </summary>
public sealed class SupervisorAcceptanceTests(PostgresFixture fixture)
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

        var registration = await _client.PutAsJsonAsync($"/v1/workers/{WorkerId}", new { });
        registration.EnsureSuccessStatusCode();
    }

    public Task DisposeAsync()
    {
        _client.Dispose();
        _factory.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task AClaimedRun_ReportsRunning_ThenTheReconcilerEndsIt_InspectionShowsFinished()
    {
        var (runId, leaseId, epoch) = await ClaimRunAsync();

        var report = await _client.PostAsync(
            $"/v1/workers/{WorkerId}/runs/{runId.ToString(CultureInfo.InvariantCulture)}/started",
            Json(new { leaseId, leaseEpoch = epoch }));
        Assert.Equal(HttpStatusCode.OK, report.StatusCode);

        // Claim -> start -> report -> Running, visible through the operator API. SPEC §11.2.
        var running = await _client.GetFromJsonAsync<JsonObject>($"/v1/agent-runs/{runId.ToString(CultureInfo.InvariantCulture)}");
        Assert.Equal("Running", running!["state"]!.GetValue<string>());

        // A run that has left Starting is not requeued by an expired lease; the reconciler ends it instead, so a
        // Supervisor that never returns cannot strand the run. SPEC §11.3.
        await ExpireAsync(runId);
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IRunReconcilerStore>();
            await store.ReconcileAsync(DateTimeOffset.UtcNow, 100, CancellationToken.None);
        }

        var finished = await _client.GetFromJsonAsync<JsonObject>($"/v1/agent-runs/{runId.ToString(CultureInfo.InvariantCulture)}");
        Assert.Equal("Finished", finished!["state"]!.GetValue<string>());
        Assert.Equal("Lost", finished["outcome"]!.GetValue<string>());
    }

    private async Task<(long RunId, long LeaseId, long Epoch)> ClaimRunAsync()
    {
        using var create = new HttpRequestMessage(HttpMethod.Post, "/v1/agent-runs")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new
                {
                    taskId = _factory.SeedTask(),
                    requirementsRevision = Contracts.Tasks.TaskRevision.FirstRevision,
                    agentId = "developer",
                    attemptId = $"attempt-{Guid.NewGuid():n}",
                    durationMinutes = 1,
                }),
                Encoding.UTF8,
                "application/json"),
        };
        create.Headers.Add("Idempotency-Key", $"create-{Guid.NewGuid():n}");

        var created = await _client.SendAsync(create);
        created.EnsureSuccessStatusCode();
        var runId = (await created.Content.ReadFromJsonAsync<JsonObject>())!["runId"]!.GetValue<long>();

        var claimed = await _client.PostAsync($"/v1/workers/{WorkerId}/leases", content: null);
        Assert.Equal(HttpStatusCode.Created, claimed.StatusCode);
        var lease = await claimed.Content.ReadFromJsonAsync<JsonObject>();
        return (runId, lease!["leaseId"]!.GetValue<long>(), lease["leaseEpoch"]!.GetValue<long>());
    }

    private async Task ExpireAsync(long runId)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        var record = await db.AgentRuns.SingleAsync(r => r.RunId == runId);
        record.Deadline = DateTimeOffset.UtcNow.AddSeconds(-1);
        await db.SaveChangesAsync();
    }

    private static StringContent Json(object body) =>
        new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
}
