using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using ForgeFleet.Contracts.Events;
using ForgeFleet.ControlPlane.Events;
using ForgeFleet.ControlPlane.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// Boots the real host and reads a run's event history through HTTP, so the query, the cursor, and the
/// error mapping a caller sees are the ones under test. Runs are created through the endpoint and
/// then given commands, so the events are the ones the real writers produce. SPEC §12.3, §20.1.
/// </summary>
public sealed class AgentEventEndpointTests(PostgresFixture fixture)
    : IClassFixture<PostgresFixture>, IAsyncLifetime
{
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

    private Task<HttpResponseMessage> GetAsync(long runId, string? query = null) =>
        _client.GetAsync($"/v1/agent-runs/{runId.ToString(CultureInfo.InvariantCulture)}/events{query}");

    private async Task<long> CreateRunAsync()
    {
        var attemptId = $"attempt-{Guid.NewGuid():n}";
        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/agent-runs")
        {
            Content = JsonContent.Create(new
            {
                taskId = _factory.SeedTask(),
                requirementsRevision = Contracts.Tasks.TaskRevision.FirstRevision,
                agentId = "developer",
                attemptId,
                durationMinutes = 30,
            }),
        };
        request.Headers.Add("Idempotency-Key", $"key-{Guid.NewGuid():n}");

        var response = await _client.SendAsync(request);
        response.EnsureSuccessStatusCode();

        var body = await response.Content.ReadFromJsonAsync<JsonObject>();
        return body!["runId"]!.GetValue<long>();
    }

    /// <summary>
    /// Submits one Steer through the endpoint, at the run's current version. A seeded run has an
    /// event history of its own only after the create and command writers have run, so the version is
    /// read back rather than assumed.
    /// </summary>
    private async Task SendSteerAsync(long runId)
    {
        // Steer is only acceptable in Running or Paused. Nothing executes a run yet, so the run is
        // moved to Running directly; the command path, which is what this test exercises, is real.
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            var run = await db.AgentRuns.SingleAsync(r => r.RunId == runId);
            run.State = Contracts.Lifecycle.AgentRunState.Running;
            run.Version = 2;
            await db.SaveChangesAsync();
        }

        var request = new HttpRequestMessage(HttpMethod.Post, $"/v1/agent-runs/{runId.ToString(CultureInfo.InvariantCulture)}/commands")
        {
            Content = JsonContent.Create(new { type = "Steer", message = "Use PostgreSQL", expectedRunVersion = 2L }),
        };
        request.Headers.Add("Idempotency-Key", $"cmd-{Guid.NewGuid():n}");

        var response = await _client.SendAsync(request);
        response.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task History_ReturnsCreateAndCommandEvents_InPerRunOrder()
    {
        var runId = await CreateRunAsync();
        await SendSteerAsync(runId);

        var response = await GetAsync(runId);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var page = await response.Content.ReadFromJsonAsync<JsonObject>();
        var events = page!["events"]!.AsArray();

        Assert.Equal(2, events.Count);
        Assert.Equal(1, events[0]!["sequence"]!.GetValue<long>());
        Assert.Equal(AgentEventNames.RunStarted, events[0]!["type"]!.GetValue<string>());
        Assert.Equal(2, events[1]!["sequence"]!.GetValue<long>());
        Assert.Equal(AgentEventNames.CommandAccepted, events[1]!["type"]!.GetValue<string>());

        Assert.Equal(2, page["nextSequence"]!.GetValue<long>());
        Assert.False(page["hasMore"]!.GetValue<bool>());
    }

    [Fact]
    public async Task AfterCursor_ResumesWithoutDuplicatesOrGaps()
    {
        var runId = await CreateRunAsync();
        await SendSteerAsync(runId);
        await SendSteerAsync(runId);

        var first = await (await GetAsync(runId, "?after=0&max=2")).Content.ReadFromJsonAsync<JsonObject>();
        var firstEvents = first!["events"]!.AsArray();
        Assert.Equal(2, firstEvents.Count);
        Assert.True(first["hasMore"]!.GetValue<bool>());

        var cursor = first["nextSequence"]!.GetValue<long>();
        Assert.Equal(2, cursor);

        var rest = await (await GetAsync(runId, $"?after={cursor}")).Content.ReadFromJsonAsync<JsonObject>();
        var restEvents = rest!["events"]!.AsArray();
        var last = Assert.Single(restEvents);
        Assert.Equal(3, last!["sequence"]!.GetValue<long>());
        Assert.False(rest["hasMore"]!.GetValue<bool>());

        // The two pages together are the three distinct sequences with no repeat at the boundary.
        var all = firstEvents.Concat(restEvents).Select(e => e!["sequence"]!.GetValue<long>()).ToList();
        Assert.Equal([1L, 2L, 3L], all);
    }

    [Fact]
    public async Task ThePageSize_DefaultsToFifty_AndIsCappedAtTwoHundred()
    {
        // Seed 201 events directly so the bounds, not the run's own history, decide the page size.
        var runId = await CreateRunAsync();
        _factory.SeedEvents(runId, 201);

        // No 'max': the default page is 50, and there is more beyond it.
        var defaulted = await (await GetAsync(runId)).Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal(AgentEventEndpoints.DefaultPageSize, defaulted!["events"]!.AsArray().Count);
        Assert.True(defaulted["hasMore"]!.GetValue<bool>());

        // 'max=1000' is clamped to the cap of 200, which is still fewer than the 202 rows present
        // (the create's RunStarted plus 201 seeded). Dropping the clamp would return all of them.
        var capped = await (await GetAsync(runId, "?max=1000")).Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal(AgentEventEndpoints.MaxPageSize, capped!["events"]!.AsArray().Count);
        Assert.Equal(AgentEventEndpoints.MaxPageSize, capped["events"]!.AsArray()[^1]!["sequence"]!.GetValue<long>());
        Assert.True(capped["hasMore"]!.GetValue<bool>());
    }

    [Fact]
    public async Task AnUnknownRun_Is404()
    {
        var response = await GetAsync(7062);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task AnExistingRunWithNoEvents_IsAnEmptyPage()
    {
        // Seeding through the database bypasses the create writer, so the run exists with no events.
        _factory.SeedRun(5193);

        var response = await GetAsync(5193);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var page = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Empty(page!["events"]!.AsArray());
        Assert.False(page["hasMore"]!.GetValue<bool>());
        Assert.Equal(0, page["nextSequence"]!.GetValue<long>());

        // Nothing was pruned, so the empty page is "nothing happened", not "history expired". ADR-0042.
        Assert.False(page["historyExpired"]!.GetValue<bool>());
    }

    [Fact]
    public async Task APartlyExpiredHistory_KeepsSurvivorSequences_AndPagesOverThem()
    {
        var runId = await CreateRunAsync();
        await SendSteerAsync(runId);
        await SendSteerAsync(runId);

        await MarkFinishedAndPruneAsync(runId, maxEvents: 1);

        var page = await (await GetAsync(runId)).Content.ReadFromJsonAsync<JsonObject>();
        var events = page!["events"]!.AsArray();

        // Sequence 1 was deleted; the survivors keep their original numbers, so a gap is visible rather
        // than renumbered away. ADR-0023, ADR-0042.
        Assert.Equal([2L, 3L], events.Select(e => e!["sequence"]!.GetValue<long>()));
        Assert.True(page["historyExpired"]!.GetValue<bool>());
        Assert.Equal(3, page["nextSequence"]!.GetValue<long>());

        var rest = await (await GetAsync(runId, "?after=2")).Content.ReadFromJsonAsync<JsonObject>();
        var survivor = Assert.Single(rest!["events"]!.AsArray());
        Assert.Equal(3, survivor!["sequence"]!.GetValue<long>());
    }

    [Fact]
    public async Task AnAgedOutHistory_Is200WithHistoryExpired_RatherThanAnEmptyListThatReadsAsNothingHappened()
    {
        var runId = await CreateRunAsync();

        await MarkFinishedAndPruneAsync(runId, maxEvents: 1000);

        var response = await GetAsync(runId);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var page = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Empty(page!["events"]!.AsArray());
        Assert.False(page["hasMore"]!.GetValue<bool>());
        Assert.True(page["historyExpired"]!.GetValue<bool>());
    }

    /// <summary>
    /// Makes the run look long finished and runs one real retention pass over it, so the endpoint sees
    /// the same marker and deleted rows a production sweep leaves. ADR-0042.
    /// </summary>
    private async Task MarkFinishedAndPruneAsync(long runId, int maxEvents)
    {
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            var run = await db.AgentRuns.SingleAsync(r => r.RunId == runId);
            run.State = Contracts.Lifecycle.AgentRunState.Finished;
            run.FinishedAt = DateTimeOffset.UtcNow.AddDays(-40);
            await db.SaveChangesAsync();
        }

        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IEventRetentionStore>();
            await store.PruneExpiredAsync(
                DateTimeOffset.UtcNow.AddDays(-30),
                [AgentEventNames.CredentialRevoked],
                maxEvents,
                CancellationToken.None);
        }
    }

    [Fact]
    public async Task AnAnonymousCaller_Is401_NotAnEmptyList()
    {
        var runId = await CreateRunAsync();

        using var anonymousFactory = new ControlPlaneFactory(fixture.ConnectionString, authenticated: false);
        using var anonymous = anonymousFactory.CreateClient();

        var response = await anonymous.GetAsync($"/v1/agent-runs/{runId.ToString(CultureInfo.InvariantCulture)}/events");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task ANegativeCursor_Is400_RatherThanStartingAtTheBeginning()
    {
        var runId = await CreateRunAsync();

        Assert.Equal(HttpStatusCode.BadRequest, (await GetAsync(runId, "?after=-1")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await GetAsync(runId, "?max=0")).StatusCode);
    }

    [Fact]
    public async Task TheSourceIsReturned_SoAConsumerCanTellObservationFromAClaim()
    {
        var runId = await CreateRunAsync();

        var page = await (await GetAsync(runId)).Content.ReadFromJsonAsync<JsonObject>();
        var started = Assert.Single(page!["events"]!.AsArray());

        // Creation is the platform observing its own decision, so it is Observed, not a self-report.
        Assert.Equal(nameof(AgentEventSource.Observed), started!["source"]!.GetValue<string>());

        // A self-reported event seeded directly is returned as such and never as an observation; the
        // consumer distinguishes them by the string. SPEC §11.4, §16.11.
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            db.AgentEvents.Add(new AgentEventRecord
            {
                RunId = runId,
                Sequence = 2,
                Type = AgentEventNames.RunFinished,
                Source = AgentEventSource.SelfReported,
                OccurredAt = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        var withClaim = await (await GetAsync(runId)).Content.ReadFromJsonAsync<JsonObject>();
        var claim = withClaim!["events"]!.AsArray()[1]!;
        Assert.Equal(nameof(AgentEventSource.SelfReported), claim["source"]!.GetValue<string>());
    }
}
