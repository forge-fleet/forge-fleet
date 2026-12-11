using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ForgeFleet.Contracts.Events;
using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.ControlPlane.Persistence;
using ForgeFleet.ControlPlane.Reconciliation;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// The Supervisor's finish report through HTTP against real PostgreSQL: a running run reaches
/// <c>Finished</c> with the reported outcome and one <c>RunFinished</c> event, a repeat is idempotent, and an early
/// or late report cannot rewrite a state the platform decided. SPEC §11.2, §11.3, §11.4, ADR-0023.
/// </summary>
public sealed class RunFinishEndpointTests(PostgresFixture fixture)
    : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private const string WorkerId = TestAuthHandler.Subject;

    private ControlPlaneFactory _factory = null!;
    private HttpClient _client = null!;
    private RecordingLifecycleGatewayClient _gateway = null!;

    public async Task InitializeAsync()
    {
        await fixture.ResetAsync();
        _gateway = new RecordingLifecycleGatewayClient();
        _factory = new ControlPlaneFactory(fixture.ConnectionString, lifecycleGateway: _gateway);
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
    public async Task AFinishReport_MovesRunningThroughFinalizingToFinished_AndAppendsOneRunFinished()
    {
        var (runId, leaseId, epoch) = await ClaimRunAsync();
        await ReportStartedAsync(runId, leaseId, epoch);

        var response = await ReportFinishedAsync(runId, leaseId, epoch, AgentRunOutcome.Completed);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal("Finished", body!["state"]!.GetValue<string>());
        Assert.Equal("Completed", body["outcome"]!.GetValue<string>());

        var run = await RunAsync(runId);
        Assert.Equal("Finished", run["state"]!.GetValue<string>());
        Assert.Equal("Completed", run["outcome"]!.GetValue<string>());

        var events = await EventsAsync(runId);
        var finished = Assert.Single(
            events,
            e => e!["type"]!.GetValue<string>() == AgentEventNames.RunFinished);
        Assert.Contains("\"outcome\":\"Completed\"", finished!["payload"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal(AgentEventSource.Observed.ToString(), finished["source"]!.GetValue<string>());
    }

    [Fact]
    public async Task ARepeatFinishReport_IsAnIdempotentNoOp_AndAppendsNoSecondEvent()
    {
        var (runId, leaseId, epoch) = await ClaimRunAsync();
        await ReportStartedAsync(runId, leaseId, epoch);
        Assert.Equal(HttpStatusCode.OK, (await ReportFinishedAsync(runId, leaseId, epoch, AgentRunOutcome.Completed)).StatusCode);

        var version = (await RunAsync(runId))["version"]!.GetValue<long>();
        var repeat = await ReportFinishedAsync(runId, leaseId, epoch, AgentRunOutcome.Completed);

        Assert.Equal(HttpStatusCode.OK, repeat.StatusCode);
        Assert.Equal("Finished", (await RunAsync(runId))["state"]!.GetValue<string>());
        Assert.Equal(version, (await RunAsync(runId))["version"]!.GetValue<long>());
        Assert.Single(
            await EventsAsync(runId),
            e => e!["type"]!.GetValue<string>() == AgentEventNames.RunFinished);
    }

    [Fact]
    public async Task AStaleEpoch_IsRefused_AndLeavesTheRunRunning()
    {
        var (runId, leaseId, epoch) = await ClaimRunAsync();
        await ReportStartedAsync(runId, leaseId, epoch);

        var stale = await ReportFinishedAsync(runId, leaseId, epoch + 1, AgentRunOutcome.Completed);

        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal("Running", (await RunAsync(runId))["state"]!.GetValue<string>());
        Assert.DoesNotContain(await EventsAsync(runId), e => e!["type"]!.GetValue<string>() == AgentEventNames.RunFinished);
    }

    [Fact]
    public async Task ALeaseHeldByAnotherWorker_Is409_AndLeavesTheRunRunning()
    {
        var (runId, leaseId, epoch) = await ClaimRunAsync();
        await ReportStartedAsync(runId, leaseId, epoch);

        // The caller is the path's worker and presents a live lease, but that lease names another worker. The fence,
        // not the caller's identity, is what refuses a report from a holder that is no longer the owner. SPEC §11.3.
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            var lease = await db.Leases.SingleAsync(l => l.LeaseId == leaseId);
            lease.WorkerId = "another-worker";
            await db.SaveChangesAsync();
        }

        var wrongWorker = await ReportFinishedAsync(runId, leaseId, epoch, AgentRunOutcome.Completed);

        Assert.Equal(HttpStatusCode.Conflict, wrongWorker.StatusCode);
        var body = await wrongWorker.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal("LeaseRefused", body!["reason"]!.GetValue<string>());
        Assert.Equal("WrongWorker", body["fence"]!.GetValue<string>());
        Assert.Equal("Running", (await RunAsync(runId))["state"]!.GetValue<string>());
        Assert.DoesNotContain(await EventsAsync(runId), e => e!["type"]!.GetValue<string>() == AgentEventNames.RunFinished);
    }

    [Fact]
    public async Task AReportForARunThatHasNotStarted_Is409_AndChangesNothing()
    {
        var (runId, leaseId, epoch) = await ClaimRunAsync();

        // The claim moved the run to Starting, but no start report has arrived. A finish claim for work that never
        // began is not this report's to make. SPEC §11.2.
        var response = await ReportFinishedAsync(runId, leaseId, epoch, AgentRunOutcome.Completed);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("Starting", (await RunAsync(runId))["state"]!.GetValue<string>());
        Assert.DoesNotContain(await EventsAsync(runId), e => e!["type"]!.GetValue<string>() == AgentEventNames.RunFinished);
    }

    [Fact]
    public async Task AReportForARunThePlatformAlreadyFinished_Is409_AndKeepsThePlatformsOutcome()
    {
        var (runId, leaseId, epoch) = await ClaimRunAsync();
        await ReportStartedAsync(runId, leaseId, epoch);

        await ExpireAsync(runId);
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IRunReconcilerStore>();
            await store.ReconcileAsync(DateTimeOffset.UtcNow, 100, CancellationToken.None);
        }

        var finished = await RunAsync(runId);
        Assert.Equal("Finished", finished["state"]!.GetValue<string>());
        Assert.Equal("Lost", finished["outcome"]!.GetValue<string>());

        var late = await ReportFinishedAsync(runId, leaseId, epoch, AgentRunOutcome.Completed);

        Assert.Equal(HttpStatusCode.Conflict, late.StatusCode);
        var body = await late.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal("RunNotFinishable", body!["reason"]!.GetValue<string>());
        Assert.Equal("Lost", (await RunAsync(runId))["outcome"]!.GetValue<string>());
    }

    [Fact]
    public async Task AMissingOrUnsupportedOutcome_Is400()
    {
        var (runId, leaseId, epoch) = await ClaimRunAsync();
        await ReportStartedAsync(runId, leaseId, epoch);

        var missing = await PostAsync(
            runId,
            new { leaseId, leaseEpoch = epoch });
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);

        var unsupported = await PostAsync(
            runId,
            new { leaseId, leaseEpoch = epoch, outcome = "Killed" });
        Assert.Equal(HttpStatusCode.BadRequest, unsupported.StatusCode);
        Assert.Equal("Running", (await RunAsync(runId))["state"]!.GetValue<string>());
    }

    [Fact]
    public async Task AFinishReport_RevokesTheAttemptCredential_AndRecordsCredentialRevoked()
    {
        var (runId, leaseId, epoch) = await ClaimRunAsync();
        await ReportStartedAsync(runId, leaseId, epoch);

        string attemptId;
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            var record = await db.AgentRuns.SingleAsync(r => r.RunId == runId);
            Assert.NotNull(record.CredentialExpiresAt);
            attemptId = record.AttemptId;
        }

        Assert.Equal(HttpStatusCode.OK, (await ReportFinishedAsync(runId, leaseId, epoch, AgentRunOutcome.Completed)).StatusCode);

        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            var record = await db.AgentRuns.SingleAsync(r => r.RunId == runId);
            Assert.Null(record.CredentialExpiresAt);
        }

        Assert.Contains($"revoke:{attemptId}:all", _gateway.Calls);
        var types = (await EventsAsync(runId)).Select(e => e!["type"]!.GetValue<string>()).ToList();
        Assert.Contains(AgentEventNames.CredentialRevoked, types);
        Assert.True(types.IndexOf(AgentEventNames.RunFinished) < types.IndexOf(AgentEventNames.CredentialRevoked));
    }

    [Fact]
    public async Task ARevocationFailure_Is503_AndLeavesTheRunRunning()
    {
        var (runId, leaseId, epoch) = await ClaimRunAsync();
        await ReportStartedAsync(runId, leaseId, epoch);
        _gateway.RevokeThrows = new HttpRequestException("unreachable");

        var response = await ReportFinishedAsync(runId, leaseId, epoch, AgentRunOutcome.Completed);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal("CredentialOperationFailed", body!["reason"]!.GetValue<string>());
        Assert.Equal("Running", (await RunAsync(runId))["state"]!.GetValue<string>());
        Assert.DoesNotContain(await EventsAsync(runId), e => e!["type"]!.GetValue<string>() == AgentEventNames.RunFinished);
    }

    [Fact]
    public async Task TheReconciler_StillCleansAFinishedRun_AndRecordsCleanupCompleted()
    {
        var (runId, leaseId, epoch) = await ClaimRunAsync();
        await ReportStartedAsync(runId, leaseId, epoch);

        Assert.Equal(HttpStatusCode.OK, (await ReportFinishedAsync(runId, leaseId, epoch, AgentRunOutcome.Completed)).StatusCode);

        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IRunReconcilerStore>();
            await store.ReconcileAsync(DateTimeOffset.UtcNow, 100, CancellationToken.None);
        }

        var run = await RunAsync(runId);
        Assert.Equal("Finished", run["state"]!.GetValue<string>());
        Assert.Equal("Succeeded", run["cleanupStatus"]!.GetValue<string>());

        var types = (await EventsAsync(runId)).Select(e => e!["type"]!.GetValue<string>()).ToList();
        Assert.Contains(AgentEventNames.RunFinished, types);
        Assert.Contains(AgentEventNames.CleanupCompleted, types);
        Assert.True(types.IndexOf(AgentEventNames.RunFinished) < types.IndexOf(AgentEventNames.CleanupCompleted));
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

    private Task<HttpResponseMessage> ReportStartedAsync(long runId, long leaseId, long epoch) =>
        _client.PostAsync(
            $"/v1/workers/{WorkerId}/runs/{runId.ToString(CultureInfo.InvariantCulture)}/started",
            new StringContent(
                JsonSerializer.Serialize(new { leaseId, leaseEpoch = epoch }),
                Encoding.UTF8,
                "application/json"));

    private Task<HttpResponseMessage> ReportFinishedAsync(
        long runId,
        long leaseId,
        long epoch,
        AgentRunOutcome outcome) =>
        PostAsync(runId, new { leaseId, leaseEpoch = epoch, outcome = outcome.ToString() });

    private Task<HttpResponseMessage> PostAsync(long runId, object body) =>
        _client.PostAsync(
            $"/v1/workers/{WorkerId}/runs/{runId.ToString(CultureInfo.InvariantCulture)}/finished",
            new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"));

    private async Task<JsonObject> RunAsync(long runId) =>
        (await _client.GetFromJsonAsync<JsonObject>($"/v1/agent-runs/{runId.ToString(CultureInfo.InvariantCulture)}"))!;

    private async Task<JsonArray> EventsAsync(long runId) =>
        (await _client.GetFromJsonAsync<JsonObject>($"/v1/agent-runs/{runId.ToString(CultureInfo.InvariantCulture)}/events"))!["events"]!.AsArray();

    private async Task ExpireAsync(long runId)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        var record = await db.AgentRuns.SingleAsync(r => r.RunId == runId);
        record.Deadline = DateTimeOffset.UtcNow.AddSeconds(-1);
        await db.SaveChangesAsync();
    }
}
