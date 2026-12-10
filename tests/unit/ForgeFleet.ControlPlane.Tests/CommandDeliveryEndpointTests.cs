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
/// Drives the command-delivery surface through HTTP against real PostgreSQL, so the paths a worker
/// actually calls are the ones under test: pull the commands for a leased run, report back, and inspect.
/// Each run is created through the run endpoint and claimed through the lease endpoint, because the
/// epoch the fence checks is minted there and seeding it by hand would hide the integration. The
/// database guarantees — the delivery key, the delivery/event commit, the fence — are why this is
/// PostgreSQL rather than a substitute. SPEC §16.4, §11.3, ADR-0022.
/// </summary>
public sealed class CommandDeliveryEndpointTests(PostgresFixture fixture)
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
        var registration = await _client.PutAsJsonAsync($"/v1/workers/{WorkerId}", new { });
        registration.EnsureSuccessStatusCode();
    }

    public Task DisposeAsync()
    {
        _client.Dispose();
        _factory.Dispose();
        return Task.CompletedTask;
    }

    /// <summary>A leased run plus a submitted command, ready to be pulled. Returns the ids and epoch.</summary>
    private async Task<(long RunId, long LeaseId, long Epoch, long CommandId, long Sequence)> SetupAsync(
        int commandLifetimeSeconds = 900)
    {
        var runId = await CreatePendingRunAsync();
        var (leaseId, epoch) = await ClaimAsync();
        await MoveToRunningAsync(runId);
        var (commandId, sequence) = await SubmitSteerAsync(runId, commandLifetimeSeconds);
        return (runId, leaseId, epoch, commandId, sequence);
    }

    private async Task<long> CreatePendingRunAsync()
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
        request.Headers.Add("Idempotency-Key", $"create-{Guid.NewGuid():n}");

        var response = await _client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<JsonObject>();
        return body!["runId"]!.GetValue<long>();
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
    /// A steer is only acceptable while <c>Running</c> or <c>Paused</c> (SPEC §9.1), so without this the
    /// command would be rejected at submit time and there would be nothing to deliver.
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

    /// <summary>Submits a command against the run's current version and returns its id and sequence.</summary>
    private async Task<(long CommandId, long Sequence)> SubmitSteerAsync(long runId, int expiresInSeconds)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        var version = await db.AgentRuns.Where(r => r.RunId == runId).Select(r => r.Version).SingleAsync();

        using var request = new HttpRequestMessage(HttpMethod.Post, $"/v1/agent-runs/{runId.ToString(CultureInfo.InvariantCulture)}/commands")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new
                {
                    type = "Steer",
                    expectedRunVersion = version,
                    message = "Use PostgreSQL instead of SQLite.",
                    expiresInSeconds,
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

    private Task<HttpResponseMessage> PullAsync(
        long runId,
        long? leaseId,
        long? epoch,
        long? afterSequence,
        string? workerId = null,
        int? max = null)
    {
        var query = new List<string>();
        if (leaseId is not null)
        {
            query.Add($"leaseId={leaseId.Value.ToString(CultureInfo.InvariantCulture)}");
        }

        if (epoch is not null)
        {
            query.Add($"leaseEpoch={epoch.Value}");
        }

        if (afterSequence is not null)
        {
            query.Add($"afterSequence={afterSequence.Value}");
        }

        if (max is not null)
        {
            query.Add($"max={max.Value}");
        }

        return _client.GetAsync(
            $"/v1/workers/{workerId ?? WorkerId}/runs/{runId.ToString(CultureInfo.InvariantCulture)}/commands?{string.Join('&', query)}");
    }

    private Task<HttpResponseMessage> AcknowledgeAsync(
        long runId,
        long commandId,
        object body,
        string? workerId = null) =>
        _client.PostAsync(
            $"/v1/workers/{workerId ?? WorkerId}/runs/{runId.ToString(CultureInfo.InvariantCulture)}/commands/{commandId}/acknowledgement",
            new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"));

    private Task<HttpResponseMessage> InspectAsync(long runId, long commandId) =>
        _client.GetAsync($"/v1/agent-runs/{runId.ToString(CultureInfo.InvariantCulture)}/commands/{commandId}");

    [Fact]
    public async Task ASubmittedCommand_ReachesDelivered_ThenAcknowledged_ThenApplied_AsInspectionReportsEach()
    {
        var (runId, leaseId, epoch, commandId, sequence) = await SetupAsync();

        // Before any pull, the command is only Accepted: persisted, not yet handed over. SPEC §12.3.
        var before = await (await InspectAsync(runId, commandId)).Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal("Accepted", before!["deliveryStatus"]!.GetValue<string>());
        Assert.Equal(0, before["deliveryAttempt"]!.GetValue<int>());

        var pull = await PullAsync(runId, leaseId, epoch, afterSequence: 0);
        Assert.Equal(HttpStatusCode.OK, pull.StatusCode);
        var batch = await pull.Content.ReadFromJsonAsync<JsonObject>();
        var delivered = Assert.Single(batch!["commands"]!.AsArray());
        Assert.Equal(commandId, delivered!["commandId"]!.GetValue<long>());
        Assert.Equal("Delivered", delivered["status"]!.GetValue<string>());
        Assert.Equal(sequence, batch["nextSequence"]!.GetValue<long>());

        var afterPull = await (await InspectAsync(runId, commandId)).Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal("Delivered", afterPull!["deliveryStatus"]!.GetValue<string>());
        Assert.Equal(epoch, afterPull["leaseEpoch"]!.GetValue<long>());
        Assert.Equal(1, afterPull["deliveryAttempt"]!.GetValue<int>());

        var acknowledged = await AcknowledgeAsync(runId, commandId, new
        {
            leaseId,
            leaseEpoch = epoch,
            status = "Acknowledged",
        });
        Assert.Equal(HttpStatusCode.OK, acknowledged.StatusCode);
        Assert.Equal(
            "Acknowledged",
            (await acknowledged.Content.ReadFromJsonAsync<JsonObject>())!["status"]!.GetValue<string>());

        var applied = await AcknowledgeAsync(runId, commandId, new
        {
            leaseId,
            leaseEpoch = epoch,
            status = "Applied",
            result = "steering delivered to the session",
        });
        Assert.Equal(HttpStatusCode.OK, applied.StatusCode);

        var final = await (await InspectAsync(runId, commandId)).Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal("Applied", final!["deliveryStatus"]!.GetValue<string>());
        Assert.Equal("steering delivered to the session", final["result"]!.GetValue<string>());
        Assert.NotNull(final["acknowledgedAt"]);
    }

    [Fact]
    public async Task ACursorPastADeliveredCommand_ReturnsAnEmptyBatchRatherThanRepeatingIt()
    {
        var (runId, leaseId, epoch, _, sequence) = await SetupAsync();

        var first = await (await PullAsync(runId, leaseId, epoch, afterSequence: 0))
            .Content.ReadFromJsonAsync<JsonObject>();
        Assert.Single(first!["commands"]!.AsArray());

        // A well-behaved worker advances its cursor to what it received; the next poll must not see it
        // again. SPEC §16.4.
        var second = await (await PullAsync(runId, leaseId, epoch, afterSequence: sequence))
            .Content.ReadFromJsonAsync<JsonObject>();

        Assert.Empty(second!["commands"]!.AsArray());
        Assert.False(second["hasMore"]!.GetValue<bool>());
        Assert.Equal(sequence, second["nextSequence"]!.GetValue<long>());
    }

    [Fact]
    public async Task ARedeliveryAfterALostAcknowledgement_AnswersTheSameDeliveryRow_NotASecondOne()
    {
        var (runId, leaseId, epoch, commandId, _) = await SetupAsync();

        // The worker pulls, then loses the response before noting the cursor. It asks again from the
        // same cursor. At-least-once means the same row is handed over as a retry, and the attempt
        // counter — not a second row — is what records it. SPEC §16.4.
        var first = await (await PullAsync(runId, leaseId, epoch, afterSequence: 0))
            .Content.ReadFromJsonAsync<JsonObject>();
        var handedOver = Assert.Single(first!["commands"]!.AsArray());
        Assert.Equal(1, handedOver!["attempt"]!.GetValue<int>());

        var second = await (await PullAsync(runId, leaseId, epoch, afterSequence: 0))
            .Content.ReadFromJsonAsync<JsonObject>();

        var redelivered = Assert.Single(second!["commands"]!.AsArray());
        Assert.Equal(commandId, redelivered!["commandId"]!.GetValue<long>());
        Assert.Equal(2, redelivered["attempt"]!.GetValue<int>());

        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        var rows = await db.CommandDeliveries.Where(d => d.CommandId == commandId).ToListAsync();
        Assert.Single(rows);
        Assert.Equal(2, rows[0].Attempt);
        Assert.Equal(Contracts.Lifecycle.CommandDeliveryStatus.Delivered, rows[0].Status);

        // The first pull's row and the redelivery's are the same fact: one Delivered event per hand-over,
        // so neither vanished. SPEC §16.11.
        var deliveredEvents = await db.AgentEvents
            .Where(e => e.Type == Contracts.Events.AgentEventNames.CommandDelivered)
            .CountAsync();
        Assert.Equal(2, deliveredEvents);
    }

    [Fact]
    public async Task AStaleEpoch_Is409_AndObservesNoCommands_TheFenceInTheNegative()
    {
        var (runId, leaseId, epoch, _, _) = await SetupAsync();

        // Epoch one lower than the run's current one: the shape a partition survivor presents after a
        // successor claimed the run. The pull must be refused, not merely filtered to an empty batch,
        // or a stale worker could still drain commands. Removing CheckWrite fails this test. SPEC §11.3.
        var pull = await PullAsync(runId, leaseId, epoch - 1, afterSequence: 0);

        Assert.Equal(HttpStatusCode.Conflict, pull.StatusCode);
        var problem = await pull.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal("LeaseRefused", problem!["reason"]!.GetValue<string>());
        Assert.Equal("StaleEpoch", problem["fence"]!.GetValue<string>());

        // Nothing was handed over, so no delivery row exists for the failed attempt.
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        Assert.Empty(await db.CommandDeliveries.ToListAsync());
    }

    [Fact]
    public async Task AWorkerCannotPullAnotherWorkersLease_ItIsRefused()
    {
        var (runId, leaseId, epoch, _, _) = await SetupAsync();

        // The path's worker id must equal the token's subject; naming another worker is a 403 before the
        // fence is even consulted. SPEC §9.1, §11.3.
        var response = await PullAsync(runId, leaseId, epoch, afterSequence: 0, workerId: "worker-other");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Pull_WithoutAnEpochOrCursor_Is400_RatherThanDefaultingToZero()
    {
        var (runId, leaseId, epoch, _, _) = await SetupAsync();

        Assert.Equal(HttpStatusCode.BadRequest, (await PullAsync(runId, leaseId, epoch: null, afterSequence: 0)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PullAsync(runId, leaseId, epoch, afterSequence: null)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PullAsync(runId, leaseId: null, epoch, afterSequence: 0)).StatusCode);
    }

    [Fact]
    public async Task ACommandThatExpiredBeforeDelivery_IsReportedExpired_AndNeverHandedOver()
    {
        // A one-second window, then move the clock past it. Expiry is judged at hand-over time, so the
        // submitter's window is enforced rather than decorative. SPEC §16.4.
        var (runId, leaseId, epoch, commandId, _) = await SetupAsync(commandLifetimeSeconds: 1);
        _factory.Clock.Advance(TimeSpan.FromSeconds(5));

        var pull = await (await PullAsync(runId, leaseId, epoch, afterSequence: 0))
            .Content.ReadFromJsonAsync<JsonObject>();
        Assert.Empty(pull!["commands"]!.AsArray());

        var inspected = await (await InspectAsync(runId, commandId)).Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal("Expired", inspected!["deliveryStatus"]!.GetValue<string>());
        Assert.Equal(0, inspected["deliveryAttempt"]!.GetValue<int>());

        // Expiry is reported through the event vocabulary's failure name, since no CommandExpired exists.
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        var failure = await db.AgentEvents.SingleAsync(e => e.Type == Contracts.Events.AgentEventNames.CommandFailed);
        Assert.Contains("\"status\":\"Expired\"", failure.PayloadJson);
    }

    [Fact]
    public async Task ACommandAppliedReport_WritesCommandApplied_Observed_AndARefusalWritesCommandFailed()
    {
        var (runId, leaseId, epoch, commandId, _) = await SetupAsync();
        await PullAsync(runId, leaseId, epoch, afterSequence: 0);

        // The adapter's confirmation, reported straight after the hand-over; only an Applied report may produce
        // CommandApplied; a refusal is CommandFailed with its code. SPEC §16.3, §16.4.
        var applied = await AcknowledgeAsync(runId, commandId, new { leaseId, leaseEpoch = epoch, status = "Applied" });
        Assert.Equal(HttpStatusCode.OK, applied.StatusCode);

        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        var appliedEvent = await db.AgentEvents.SingleAsync(e => e.Type == Contracts.Events.AgentEventNames.CommandApplied);

        // The Supervisor's report is the platform's observation, never an agent's claim promoted to state.
        Assert.Equal(Contracts.Events.AgentEventSource.Observed, appliedEvent.Source);
        Assert.True(appliedEvent.ToDomain().IsAuthoritative);
    }

    [Fact]
    public async Task ARuntimeRefusal_WritesCommandFailed_WithTheAdaptersCode()
    {
        var (runId, leaseId, epoch, commandId, _) = await SetupAsync();
        await PullAsync(runId, leaseId, epoch, afterSequence: 0);

        var failed = await AcknowledgeAsync(runId, commandId, new
        {
            leaseId,
            leaseEpoch = epoch,
            status = "Failed",
            errorCode = "UnsupportedDeliveryMode",
            result = "This runtime does not support steering mode 'Immediate'.",
        });
        Assert.Equal(HttpStatusCode.OK, failed.StatusCode);

        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        var failureEvent = await db.AgentEvents.SingleAsync(e => e.Type == Contracts.Events.AgentEventNames.CommandFailed);
        Assert.Equal(Contracts.Events.AgentEventSource.Observed, failureEvent.Source);
        Assert.Contains("\"status\":\"Failed\"", failureEvent.PayloadJson);
        Assert.Contains("UnsupportedDeliveryMode", failureEvent.PayloadJson);

        // No CommandApplied was written for a refused command.
        Assert.DoesNotContain(
            await db.AgentEvents.Select(e => e.Type).ToListAsync(),
            type => type == Contracts.Events.AgentEventNames.CommandApplied);
    }

    [Fact]
    public async Task AnAcknowledgementFromAStaleEpoch_Is409_AndDoesNotAdvanceTheDelivery()
    {
        var (runId, leaseId, epoch, commandId, _) = await SetupAsync();
        await PullAsync(runId, leaseId, epoch, afterSequence: 0);

        var response = await AcknowledgeAsync(runId, commandId, new
        {
            leaseId,
            leaseEpoch = epoch - 1,
            status = "Acknowledged",
        });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(
            "StaleEpoch",
            (await response.Content.ReadFromJsonAsync<JsonObject>())!["fence"]!.GetValue<string>());

        // A late result from an older epoch is refused, never applied. SPEC §11.3.
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        var row = await db.CommandDeliveries.SingleAsync(d => d.CommandId == commandId);
        Assert.Equal(Contracts.Lifecycle.CommandDeliveryStatus.Delivered, row.Status);
    }

    [Fact]
    public async Task ASecondAppliedReport_Is409_AndLeavesTheTerminalStatusAlone()
    {
        var (runId, leaseId, epoch, commandId, _) = await SetupAsync();
        await PullAsync(runId, leaseId, epoch, afterSequence: 0);
        await AcknowledgeAsync(runId, commandId, new { leaseId, leaseEpoch = epoch, status = "Acknowledged" });
        await AcknowledgeAsync(runId, commandId, new { leaseId, leaseEpoch = epoch, status = "Applied" });

        // Applied is terminal; a duplicate report must not regress it, and the answer says why rather
        // than pretending success. SPEC §16.4.
        var duplicate = await AcknowledgeAsync(runId, commandId, new
        {
            leaseId,
            leaseEpoch = epoch,
            status = "Applied",
        });

        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        var problem = await duplicate.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal("DeliveryStatusNotAllowed", problem!["reason"]!.GetValue<string>());
        Assert.Equal("Applied", problem["deliveryStatus"]!.GetValue<string>());

        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        Assert.Equal(
            Contracts.Lifecycle.CommandDeliveryStatus.Applied,
            (await db.CommandDeliveries.SingleAsync(d => d.CommandId == commandId)).Status);
    }

    [Fact]
    public async Task AcknowledgingACommandThisGrantNeverReceived_Is409_InsteadOfInventingADelivery()
    {
        var (runId, leaseId, epoch, commandId, _) = await SetupAsync();

        var response = await AcknowledgeAsync(runId, commandId, new
        {
            leaseId,
            leaseEpoch = epoch,
            status = "Acknowledged",
        });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(
            "CommandNotDelivered",
            (await response.Content.ReadFromJsonAsync<JsonObject>())!["reason"]!.GetValue<string>());
    }

    [Fact]
    public async Task AcknowledgingAStatusAWorkerDoesNotReport_Is400()
    {
        var (runId, leaseId, epoch, commandId, _) = await SetupAsync();

        // 'Delivered' is what the Control Plane writes; a worker reporting it would be inventing a
        // hand-over. SPEC §16.3.
        var response = await AcknowledgeAsync(runId, commandId, new
        {
            leaseId,
            leaseEpoch = epoch,
            status = "Delivered",
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task AcknowledgingWithAnUnknownField_Is400_NotSilentlyIgnored()
    {
        var (runId, leaseId, epoch, commandId, _) = await SetupAsync();

        var response = await AcknowledgeAsync(runId, commandId, new
        {
            leaseId,
            leaseEpoch = epoch,
            status = "Acknowledged",
            workerId = "someone-else",
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Contains("workerId", problem!["detail"]!.GetValue<string>());
    }

    [Fact]
    public async Task Inspect_UnknownCommand_Is404()
    {
        var (runId, _, _, _, _) = await SetupAsync();

        var response = await InspectAsync(runId, 731);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(
            "CommandNotFound",
            (await response.Content.ReadFromJsonAsync<JsonObject>())!["reason"]!.GetValue<string>());
    }

    [Fact]
    public async Task Inspect_RequiresAnAuthenticatedOperator()
    {
        var (runId, _, _, commandId, _) = await SetupAsync();

        using var anonymous = new ControlPlaneFactory(fixture.ConnectionString, authenticated: false);
        using var client = anonymous.CreateClient();

        var response = await client.GetAsync($"/v1/agent-runs/{runId.ToString(CultureInfo.InvariantCulture)}/commands/{commandId}");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }
}
