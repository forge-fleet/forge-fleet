using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.ControlPlane.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// The Supervisor's start report through HTTP against real PostgreSQL: a claimed run moves
/// <c>Starting → Running</c>, a repeat is idempotent, and a fenced report is refused. This is the only caller of the
/// edge, so the report is the Supervisor's observation rather than a lease side effect. SPEC §11.2, §11.3.
/// </summary>
public sealed class RunStartEndpointTests(PostgresFixture fixture)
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
    public async Task AClaimedRun_BecomesRunning_WhenTheSupervisorReportsItStarted_AndARepeatIsIdempotent()
    {
        var (runId, leaseId, epoch) = await ClaimRunAsync();

        var first = await ReportAsync(runId, leaseId, epoch);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal("Running", (await first.Content.ReadFromJsonAsync<JsonObject>())!["state"]!.GetValue<string>());
        Assert.Equal("Running", await StateAsync(runId));

        // A retry of an unconfirmed report must not fault or double-advance: the run's version stays put.
        var versionAfterFirst = await VersionAsync(runId);
        var repeat = await ReportAsync(runId, leaseId, epoch);
        Assert.Equal(HttpStatusCode.OK, repeat.StatusCode);
        Assert.Equal("Running", await StateAsync(runId));
        Assert.Equal(versionAfterFirst, await VersionAsync(runId));
    }

    [Fact]
    public async Task AStaleEpoch_IsRefused_AndLeavesTheRunInStarting()
    {
        var (runId, leaseId, epoch) = await ClaimRunAsync();

        var stale = await ReportAsync(runId, leaseId, epoch + 1);

        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal("Starting", await StateAsync(runId));
    }

    [Fact]
    public async Task AReportForARunMovedOutOfStartingBeforeAnyStart_Is409_AndTheSupervisorDoesNotKeepIt()
    {
        var (runId, leaseId, epoch) = await ClaimRunAsync();

        // The reconciler moves Starting -> Terminating on a deadline before any start report, and it never ends the
        // lease, so the fence still passes. There is no StartedAt, so this is not a repeat of a real start: accepting it
        // would let the Supervisor run an agent on a run the platform has already ended. SPEC §11.2, ADR-0027.
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            var record = await db.AgentRuns.SingleAsync(r => r.RunId == runId);
            var run = record.ToDomain();
            Assert.True(run.TryTerminate(RunTerminationReason.Deadline, DateTimeOffset.UtcNow, TimeSpan.Zero));
            record.State = run.State;
            record.Version = run.Version;
            record.TerminationReason = run.TerminationReason;
            record.GraceExpiresAt = run.GraceExpiresAt;
            await db.SaveChangesAsync();
        }

        var refused = await ReportAsync(runId, leaseId, epoch);

        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        var body = await refused.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal("RunNotStartable", body!["reason"]!.GetValue<string>());
    }

    [Fact]
    public async Task AReportWithoutTheEpoch_Is400_NotDefaulted()
    {
        var (runId, leaseId, _) = await ClaimRunAsync();

        var response = await _client.PostAsync(
            $"/v1/workers/{WorkerId}/runs/{runId.ToString(CultureInfo.InvariantCulture)}/started",
            new StringContent(
                JsonSerializer.Serialize(new { leaseId }),
                Encoding.UTF8,
                "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("Starting", await StateAsync(runId));
    }

    /// <summary>Creates a run and claims it, returning the run id, lease id, and fencing epoch to report under.</summary>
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
        Assert.Equal(runId, lease!["runId"]!.GetValue<long>());
        return (runId, lease["leaseId"]!.GetValue<long>(), lease["leaseEpoch"]!.GetValue<long>());
    }

    private Task<HttpResponseMessage> ReportAsync(long runId, long leaseId, long epoch) =>
        _client.PostAsync(
            $"/v1/workers/{WorkerId}/runs/{runId.ToString(CultureInfo.InvariantCulture)}/started",
            new StringContent(
                JsonSerializer.Serialize(new { leaseId, leaseEpoch = epoch }),
                Encoding.UTF8,
                "application/json"));

    private async Task<string> StateAsync(long runId) =>
        (await _client.GetFromJsonAsync<JsonObject>($"/v1/agent-runs/{runId.ToString(CultureInfo.InvariantCulture)}"))!["state"]!.GetValue<string>();

    private async Task<long> VersionAsync(long runId) =>
        (await _client.GetFromJsonAsync<JsonObject>($"/v1/agent-runs/{runId.ToString(CultureInfo.InvariantCulture)}"))!["version"]!.GetValue<long>();
}
