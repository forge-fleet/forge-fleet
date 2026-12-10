using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.ControlPlane.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// Drives the workspace lifecycle surface over HTTP against real PostgreSQL: record a namespace at a held
/// epoch, report each cleanup step, and list what still needs reclaiming. These are the Control Plane's half of
/// issue #33 — the Worker creates and deletes, the Control Plane records — and the fences and transitions that
/// make the record trustworthy are what is under test. SPEC §11.2, §11.3, §16.8, LC-13.
/// </summary>
public sealed class WorkspaceEndpointTests(PostgresFixture fixture)
    : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private const string WorkerId = TestAuthHandler.Subject;

    private static readonly string[] Kubernetes = ["kubernetes"];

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

    private async Task<(long RunId, long Epoch)> CreateRunAndClaimAsync(string attemptId)
    {
        using var create = new HttpRequestMessage(HttpMethod.Post, "/v1/agent-runs")
        {
            Content = JsonContent.Create(new
            {
                taskId = _factory.SeedTask(),
                requirementsRevision = Contracts.Tasks.TaskRevision.FirstRevision,
                agentId = "developer",
                attemptId,
            }),
        };
        create.Headers.Add("Idempotency-Key", $"key-{attemptId}");
        (await _client.SendAsync(create)).EnsureSuccessStatusCode();

        await _client.PutAsJsonAsync($"/v1/workers/{WorkerId}", new { capabilities = Kubernetes });
        var claim = await _client.PostAsync($"/v1/workers/{WorkerId}/leases", content: null);
        var body = await claim.Content.ReadFromJsonAsync<JsonObject>();
        return (body!["runId"]!.GetValue<long>(), body["leaseEpoch"]!.GetValue<long>());
    }

    private Task<HttpResponseMessage> RecordAsync(long runId, object body) =>
        _client.PutAsJsonAsync($"/v1/workers/{WorkerId}/runs/{runId.ToString(CultureInfo.InvariantCulture)}/workspace", body);

    private Task<HttpResponseMessage> CleanupAsync(long runId, object body) =>
        _client.PutAsJsonAsync($"/v1/workers/{WorkerId}/runs/{runId.ToString(CultureInfo.InvariantCulture)}/cleanup", body);

    private Task<HttpResponseMessage> PendingCleanupAsync() =>
        _client.GetAsync($"/v1/workers/{WorkerId}/cleanup");

    [Fact]
    public async Task RecordingTheNamespace_IsIdempotent_AndFenced()
    {
        var (runId, epoch) = await CreateRunAndClaimAsync("attempt-1");

        Assert.Equal(HttpStatusCode.NoContent, (await RecordAsync(runId, new { leaseEpoch = epoch, workspaceId = "ws-attempt-1" })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await RecordAsync(runId, new { leaseEpoch = epoch, workspaceId = "ws-attempt-1" })).StatusCode);

        var conflict = await RecordAsync(runId, new { leaseEpoch = epoch, workspaceId = "ws-other" });
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);

        var stale = await RecordAsync(runId, new { leaseEpoch = epoch + 1, workspaceId = "ws-attempt-1" });
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        var problem = await stale.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal("Fenced", problem!["reason"]!.GetValue<string>());

        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        var record = await db.AgentRuns.SingleAsync(r => r.RunId == runId);
        Assert.Equal("ws-attempt-1", record.WorkspaceId);
    }

    [Fact]
    public async Task RecordingWithoutAFence_Is400()
    {
        var (runId, _) = await CreateRunAndClaimAsync("attempt-1");

        var response = await RecordAsync(runId, new { workspaceId = "ws-attempt-1" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Cleanup_OnALiveRun_Is409_AndDoesNotReclaim()
    {
        var (runId, epoch) = await CreateRunAndClaimAsync("attempt-1");
        await RecordAsync(runId, new { leaseEpoch = epoch, workspaceId = "ws-attempt-1" });

        var response = await CleanupAsync(runId, new { leaseEpoch = epoch, status = "InProgress" });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal("RunNotFinished", problem!["reason"]!.GetValue<string>());
    }

    [Fact]
    public async Task Cleanup_RefusesPendingAndASkippedStep_ButAcceptsTheTable()
    {
        var (runId, epoch) = await CreateFinishedProvisionedRunAsync("attempt-1");
        await FinishAsync(runId);

        // Pending is a run's initial value, not a step a Worker reports.
        var pending = await CleanupAsync(runId, new { leaseEpoch = epoch, status = "Pending" });
        Assert.Equal(HttpStatusCode.BadRequest, pending.StatusCode);

        // Succeeded from Pending is refused: the table requires InProgress first.
        var skipped = await CleanupAsync(runId, new { leaseEpoch = epoch, status = "Succeeded" });
        Assert.Equal(HttpStatusCode.Conflict, skipped.StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await CleanupAsync(runId, new { leaseEpoch = epoch, status = "InProgress" })).StatusCode);

        // An unfinished reclaim has no completion instant, so it cannot be measured as a zero-second lag.
        // SPEC §16.11, LC-13.
        Assert.Null(await CleanupCompletedAtAsync(runId));

        Assert.Equal(HttpStatusCode.OK, (await CleanupAsync(runId, new { leaseEpoch = epoch, status = "Succeeded" })).StatusCode);
        Assert.NotNull(await CleanupCompletedAtAsync(runId));
    }

    private async Task<DateTimeOffset?> CleanupCompletedAtAsync(long runId)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        return (await db.AgentRuns.SingleAsync(r => r.RunId == runId)).CleanupCompletedAt;
    }

    [Fact]
    public async Task ACleanupFailure_LeavesTheStatusFailed_AndTheRunARetriedCandidate()
    {
        var (runId, epoch) = await CreateFinishedProvisionedRunAsync("attempt-1");
        await FinishAsync(runId);

        await CleanupAsync(runId, new { leaseEpoch = epoch, status = "InProgress" });
        var failed = await CleanupAsync(runId, new { leaseEpoch = epoch, status = "Failed", detail = "forbidden" });
        Assert.Equal(HttpStatusCode.OK, failed.StatusCode);

        // The run is still listed as cleanup work, so the Worker retries it; its outcome is untouched. LC-13.
        var pending = await (await PendingCleanupAsync()).Content.ReadFromJsonAsync<JsonObject>();
        Assert.Contains(pending!["runs"]!.AsArray(), r => r!["runId"]!.GetValue<long>() == runId);

        var outcomeBefore = await ReadOutcomeAsync(runId);
        Assert.Equal(AgentRunOutcome.Lost, outcomeBefore);
    }

    [Fact]
    public async Task OnlyTheSucceededStep_EmitsCleanupCompleted()
    {
        // A consumer filtering CleanupCompleted must not see it for InProgress (a reclaim that started) or Failed
        // (one still retrying). The status changes either way; only a completed reclaim emits the event.
        // SPEC §11.2, §16.11, LC-13.
        var (runId, epoch) = await CreateFinishedProvisionedRunAsync("attempt-1");
        await FinishAsync(runId);

        await CleanupAsync(runId, new { leaseEpoch = epoch, status = "InProgress" });
        await CleanupAsync(runId, new { leaseEpoch = epoch, status = "Failed", detail = "forbidden" });
        Assert.Empty(await CleanupCompletedAsync(runId));

        await CleanupAsync(runId, new { leaseEpoch = epoch, status = "InProgress" });
        await CleanupAsync(runId, new { leaseEpoch = epoch, status = "Succeeded" });
        Assert.Single(await CleanupCompletedAsync(runId));
    }

    [Fact]
    public async Task ASucceededRun_IsNoLongerCleanupWork()
    {
        var (runId, epoch) = await CreateFinishedProvisionedRunAsync("attempt-1");
        await FinishAsync(runId);

        await CleanupAsync(runId, new { leaseEpoch = epoch, status = "InProgress" });
        await CleanupAsync(runId, new { leaseEpoch = epoch, status = "Succeeded" });

        var pending = await (await PendingCleanupAsync()).Content.ReadFromJsonAsync<JsonObject>();
        Assert.DoesNotContain(pending!["runs"]!.AsArray(), r => r!["runId"]!.GetValue<long>() == runId);
    }

    private async Task<(long RunId, long Epoch)> CreateFinishedProvisionedRunAsync(string attemptId)
    {
        var (runId, epoch) = await CreateRunAndClaimAsync(attemptId);
        await RecordAsync(runId, new { leaseEpoch = epoch, workspaceId = $"ws-{attemptId}" });
        return (runId, epoch);
    }

    /// <summary>Drives the run to <c>Finished</c> through the store, the path the deadline reconciler uses.</summary>
    private async Task FinishAsync(long runId)
    {
        await using var db = await fixture.CreateDbContextAsync();
        var record = await db.AgentRuns.SingleAsync(r => r.RunId == runId);
        var run = record.ToDomain();
        run.TryTerminate(RunTerminationReason.Deadline, DateTimeOffset.UtcNow, TimeSpan.Zero);
        run.TryCompleteTermination(DateTimeOffset.UtcNow);
        record.State = run.State;
        record.Outcome = run.Outcome;
        await db.SaveChangesAsync();
    }

    private async Task<IReadOnlyList<AgentEventRecord>> CleanupCompletedAsync(long runId)
    {
        await using var db = await fixture.CreateDbContextAsync();
        return await db.AgentEvents
            .AsNoTracking()
            .Where(e => e.RunId == runId && e.Type == ForgeFleet.Contracts.Events.AgentEventNames.CleanupCompleted)
            .ToListAsync();
    }

    private async Task<AgentRunOutcome?> ReadOutcomeAsync(long runId)
    {
        await using var db = await fixture.CreateDbContextAsync();
        return (await db.AgentRuns.AsNoTracking().SingleAsync(r => r.RunId == runId)).Outcome;
    }
}
