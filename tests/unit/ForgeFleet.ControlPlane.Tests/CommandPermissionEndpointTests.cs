using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.ControlPlane.Authorization;

namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// Proves the precondition read agrees with the submit path, over HTTP: what the endpoint calls allowed
/// is what a submission is accepted as, and what it calls refused is the same refusal a submission gets.
/// The projection's own table-driven equality is in the Contracts tests; these are the endpoint's
/// guarantees. SPEC §9.1, §12.3, §16.10.
/// </summary>
public sealed class CommandPermissionEndpointTests(PostgresFixture fixture)
    : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private const long RunningRunId = 71;
    private const long PausedRunId = 72;
    private const long FinalizingRunId = 73;

    private ControlPlaneFactory _factory = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        await fixture.ResetAsync();

        _factory = new ControlPlaneFactory(fixture.ConnectionString);
        _client = _factory.CreateClient();

        _factory.SeedRun(RunningRunId);
        _factory.SeedRun(PausedRunId, AgentRunState.Paused);
        _factory.SeedRun(FinalizingRunId, AgentRunState.Finalizing);
    }

    public Task DisposeAsync()
    {
        _client.Dispose();
        _factory.Dispose();
        return Task.CompletedTask;
    }

    private static Task<HttpResponseMessage> ReadAsync(HttpClient client, long runId) =>
        client.GetAsync($"/v1/agent-runs/{runId.ToString(CultureInfo.InvariantCulture)}/command-permissions");

    private static string? ReasonOf(JsonObject body, AgentCommandType type) =>
        EntryOf(body, type)["reason"]?.GetValue<string>();

    private static JsonObject EntryOf(JsonObject body, AgentCommandType type) =>
        body["commands"]!.AsArray()
            .Select(entry => entry!.AsObject())
            .Single(entry => entry["type"]!.GetValue<string>() == type.ToString());

    private static bool AllowedOf(JsonObject body, AgentCommandType type) =>
        EntryOf(body, type)["allowed"]!.GetValue<bool>();

    [Fact]
    public async Task Read_ListsEveryCommandType_WithVerdictAndConfirmation()
    {
        var response = await ReadAsync(_client, RunningRunId);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = (await response.Content.ReadFromJsonAsync<JsonObject>())!;

        Assert.Equal(RunningRunId, body["runId"]!.GetValue<long>());
        Assert.Equal("Running", body["state"]!.GetValue<string>());

        // Every command type, including Cancel which AgentCommandType already carries beyond §16.10's eight.
        var types = body["commands"]!.AsArray()
            .Select(entry => entry!["type"]!.GetValue<string>())
            .ToHashSet();
        Assert.Equal(
            Enum.GetValues<AgentCommandType>().Select(t => t.ToString()).ToHashSet(),
            types);

        foreach (var entry in body["commands"]!.AsArray().Select(e => e!.AsObject()))
        {
            Assert.NotNull(entry["confirmation"]!.GetValue<string>());
        }

        Assert.Equal("NotRequired", EntryOf(body, AgentCommandType.Steer)["confirmation"]!.GetValue<string>());
        Assert.Equal(
            "RequiredExceptIncidentAutomation",
            EntryOf(body, AgentCommandType.Kill)["confirmation"]!.GetValue<string>());
    }

    [Fact]
    public async Task PausedRun_OffersSteer_AndRefusesToPauseAgain()
    {
        var body = (await (await ReadAsync(_client, PausedRunId)).Content.ReadFromJsonAsync<JsonObject>())!;

        // Steering is accepted while paused, so a surface offers it. §16.5.
        Assert.True(AllowedOf(body, AgentCommandType.Steer));
        Assert.True(AllowedOf(body, AgentCommandType.Resume));

        // Pause is *acceptable* while paused, but the closed table has no Paused -> Pausing edge, so a
        // second Pause is a 409 IllegalTransition rather than a 422 state rejection. Reporting the two
        // apart is exactly why a surface must ask instead of guessing from the run's state. §11.2.
        Assert.False(AllowedOf(body, AgentCommandType.Pause));
        Assert.Equal("Transition", ReasonOf(body, AgentCommandType.Pause));

        // "No ordinary work" is the run's LLM property, not a command refusal: a paused run has
        // confirmed cessation of new turns. The projection reports commands, so the claim is asserted
        // here as the state's own predicate instead of being read as a missing entry. §16.5.
        Assert.False(AgentRunState.Paused.AcceptsOrdinaryLlmWork());
    }

    [Fact]
    public async Task FinalizingRun_RefusesSteer_AndOffersKill_BeforeAnySubmission()
    {
        var body = (await (await ReadAsync(_client, FinalizingRunId)).Content.ReadFromJsonAsync<JsonObject>())!;

        Assert.False(AllowedOf(body, AgentCommandType.Steer));
        Assert.Equal("StateMachine", ReasonOf(body, AgentCommandType.Steer));
        Assert.True(AllowedOf(body, AgentCommandType.Kill));
    }

    [Fact]
    public async Task MissingCapability_IsRefusedWithItsName_AndMatchesThe403TheSubmitPathReturns()
    {
        using var factory = new ControlPlaneFactory(
            fixture.ConnectionString,
            capabilities: [ControlPlaneCapabilities.Steer]);
        using var client = factory.CreateClient();

        var body = (await (await ReadAsync(client, RunningRunId)).Content.ReadFromJsonAsync<JsonObject>())!;
        var budgetEntry = EntryOf(body, AgentCommandType.ExtendBudget);

        Assert.False(budgetEntry["allowed"]!.GetValue<bool>());
        Assert.Equal("Capability", budgetEntry["reason"]!.GetValue<string>());
        Assert.Equal("budget", budgetEntry["capability"]!.GetValue<string>());

        // The read and the submission must give the same answer: the 403 the gate returns names the same
        // capability the projection reported. §16.10 AC, ADR-0031.
        var submit = await client.PostAsync(
            $"/v1/agent-runs/{RunningRunId}/commands",
            new StringContent(
                JsonSerializer.Serialize(new
                {
                    type = "ExtendBudget",
                    idempotencyKey = "budget-without-capability",
                    expectedRunVersion = 2,
                    inputTokenLimit = 10,
                    outputTokenLimit = 10,
                    requestLimit = 10,
                    maxConcurrentRequests = 1,
                }),
                Encoding.UTF8,
                "application/json"));

        Assert.Equal(HttpStatusCode.Forbidden, submit.StatusCode);
        var problem = (await submit.Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.Equal("CapabilityRequired", problem["reason"]!.GetValue<string>());
        Assert.Equal(budgetEntry["capability"]!.GetValue<string>(), problem["capability"]!.GetValue<string>());
    }

    [Fact]
    public async Task CapabilityIsJudgedBeforeState_SoAFinalizingRunStillNamesTheMissingCapability()
    {
        // The run is finalizing, so the state accepts Kill; pick a command the state would *also* refuse so
        // the two answers differ. Steer is refused by the state, and the token lacks `steer` too: the gate
        // runs before the handler, so the answer must name the capability, exactly as the middleware's 403
        // does. Pinning this over HTTP is what proves the order, not the projection's unit test alone.
        using var factory = new ControlPlaneFactory(
            fixture.ConnectionString,
            capabilities: [ControlPlaneCapabilities.Kill]);
        using var client = factory.CreateClient();

        var body = (await (await ReadAsync(client, FinalizingRunId)).Content.ReadFromJsonAsync<JsonObject>())!;
        var steer = EntryOf(body, AgentCommandType.Steer);

        Assert.False(steer["allowed"]!.GetValue<bool>());
        Assert.Equal("Capability", steer["reason"]!.GetValue<string>());
        Assert.Equal("steer", steer["capability"]!.GetValue<string>());

        var submit = await client.PostAsync(
            $"/v1/agent-runs/{FinalizingRunId}/commands",
            new StringContent(
                JsonSerializer.Serialize(new
                {
                    type = "Steer",
                    idempotencyKey = "steer-without-capability",
                    expectedRunVersion = 2,
                    message = "This submission is refused by the gate, never by the state.",
                }),
                Encoding.UTF8,
                "application/json"));

        Assert.Equal(HttpStatusCode.Forbidden, submit.StatusCode);
        var problem = (await submit.Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.Equal("CapabilityRequired", problem["reason"]!.GetValue<string>());
        Assert.Equal(steer["capability"]!.GetValue<string>(), problem["capability"]!.GetValue<string>());
    }

    [Fact]
    public async Task NoRuntimeAdapter_ReportsUnknownDeliveryModes_AndAdvertisesNone()
    {
        var body = (await (await ReadAsync(_client, RunningRunId)).Content.ReadFromJsonAsync<JsonObject>())!;
        var delivery = body["deliveryModes"]!.AsObject();

        // The word is asserted literally: `unknown`, never a default that could read as a supported mode.
        // LC-02, §16.3.
        Assert.Equal("unknown", delivery["status"]!.GetValue<string>());
        Assert.False(string.IsNullOrWhiteSpace(delivery["reason"]!.GetValue<string>()));

        var modes = delivery["modes"]!.AsObject();
        Assert.Equal(Enum.GetValues<DeliveryMode>().Length, modes.Count);
        // The keys are the mode names, like every other enum on this API, so a client branches on
        // "Immediate" rather than on an ordinal it would have to map back.
        Assert.Equal(
            Enum.GetValues<DeliveryMode>().Select(mode => mode.ToString()).ToHashSet(),
            modes.Select(pair => pair.Key).ToHashSet());
        // Every mode is explicitly unknown, never true and never a silent default. LC-02, §16.3.
        Assert.All(modes, pair => Assert.Null(pair.Value));
    }

    [Fact]
    public async Task AnotherProjectsRun_Is404_NotAProjectionOfItsState()
    {
        // A different owner seeds its own project, so its token resolves to a project the seeded run is
        // not in. The read is 404 there rather than a projection of another project's state. ADR-0030.
        using var factory = new ControlPlaneFactory(
            fixture.ConnectionString,
            subject: "someone-else",
            capabilities: ControlPlaneCapabilities.All);
        using var client = factory.CreateClient();

        Assert.NotEqual(_factory.ProjectId, factory.ProjectId);

        var response = await ReadAsync(client, RunningRunId);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task AnonymousCaller_Is401()
    {
        using var factory = new ControlPlaneFactory(fixture.ConnectionString, authenticated: false);
        using var client = factory.CreateClient();

        var response = await ReadAsync(client, RunningRunId);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }
}
