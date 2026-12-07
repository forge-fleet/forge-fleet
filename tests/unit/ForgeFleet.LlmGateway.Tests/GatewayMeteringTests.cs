using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.Contracts.Llm;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace ForgeFleet.LlmGateway.Tests;

/// <summary>
/// Gate 1 of M0: Copilot BYOK through the Gateway. These tests use a fake provider, so they
/// prove the Gateway's own behavior — token scoping, budget accounting, and key confinement —
/// and say nothing about a real provider. A real-provider smoke test is described separately in
/// [docs/m0-poc.md](../../../docs/m0-poc.md) and is not automated here.
/// </summary>
[Collection(PostgresGrantCollection.Name)]
public sealed class GatewayMeteringTests(PostgresGrantFixture fixture) : IAsyncLifetime
{
    public async Task InitializeAsync()
    {
        await fixture.InitializeSchemaAsync();
        await fixture.ResetAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task AForwardedRequest_UsesTheAgentTokenAndReturnsTheProviderBody()
    {
        using var factory = new GatewayFactory(fixture);
        var grant = await factory.MintAsync();
        factory.Provider.RespondSuccess();
        using var agent = factory.CreateAgentClient(grant.Token);

        using var response = await agent.PostAsync("/v1/chat/completions", GatewayFactory.ChatRequest());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("chatcmpl-fake", body, StringComparison.Ordinal);

        var call = Assert.Single(factory.Provider.Calls);
        Assert.Equal("deepseek-v4.1-flash:cloud", FakeProviderClient.ModelOf(call));
    }

    [Fact]
    public async Task TheUpstreamKey_NeverAppearsInAResponse()
    {
        using var factory = new GatewayFactory(fixture);
        // SPEC LLM-01: the agent holds an attempt token, never the provider key.
        var grant = await factory.MintAsync();
        factory.Provider.RespondSuccess();
        using var agent = factory.CreateAgentClient(grant.Token);

        using var response = await agent.PostAsync("/v1/chat/completions", GatewayFactory.ChatRequest());
        var body = await response.Content.ReadAsStringAsync();

        Assert.DoesNotContain(GatewayFactory.ProviderApiKey, body, StringComparison.Ordinal);
        Assert.DoesNotContain(GatewayFactory.ProviderApiKey, grant.Token, StringComparison.Ordinal);
        Assert.False(response.Headers.Contains("X-Provider-Key"));
    }

    [Fact]
    public async Task TheHealthEndpoint_ReportsPresenceOfTheKeyButNeverItsValue()
    {
        using var factory = new GatewayFactory(fixture);
        using var client = factory.CreateClient();

        var body = await client.GetStringAsync("/healthz");

        Assert.Contains("\"keyConfigured\":true", body, StringComparison.Ordinal);
        Assert.DoesNotContain(GatewayFactory.ProviderApiKey, body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NotConfiguredOperatorCredential_DisablesMintingRatherThanOpeningIt()
    {
        // SPEC §17 SEC-06: fail closed. An unset operator token must not mean "no auth needed".
        using var factory = new GatewayFactory(fixture, operatorToken: string.Empty);
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/attempt-grants")
        {
            Content = JsonContent.Create(new MintGrantRequest { AttemptId = "attempt-no-auth" }),
        };
        // The credential that would be correct if the Gateway were configured. An unset operator
        // token must refuse it, not treat "no expected value" as "any value passes".
        request.Headers.Add("Authorization", $"Bearer {GatewayFactory.OperatorToken}");

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task MintingWithoutTheOperatorCredential_IsRefused()
    {
        using var factory = new GatewayFactory(fixture);
        using var client = factory.CreateClient();

        using var response = await client.PostAsync(
            "/v1/attempt-grants",
            JsonContent.Create(new MintGrantRequest { AttemptId = "attempt-no-header" }));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task TheRawAttemptToken_IsNotStoredByTheGateway()
    {
        using var factory = new GatewayFactory(fixture);
        // SPEC LLM-01: the Gateway keeps a hash, so a dump of its state cannot be replayed.
        var grant = await factory.MintAsync(attemptId: "attempt-hash-check");

        var store = factory.Services.GetRequiredService<IGrantStore>();
        var stored = await store.FindAsync(AttemptToken.Hash(grant.Token), CancellationToken.None);

        // Found by hash, so the lookup key is the hash and the raw value is not a key at all.
        Assert.NotNull(stored);
        Assert.Equal("attempt-hash-check", stored.Grant.AttemptId);
        Assert.Null(await store.FindAsync(grant.Token, CancellationToken.None));
        Assert.NotEqual(grant.Token, stored.Grant.TokenHash);
    }

    [Fact]
    public async Task AnUnknownToken_IsRefusedWithoutCallingTheProvider()
    {
        using var factory = new GatewayFactory(fixture);
        using var agent = factory.CreateAgentClient("not-a-real-token");

        using var response = await agent.PostAsync("/v1/chat/completions", GatewayFactory.ChatRequest());

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(factory.Provider.Calls);
    }

    [Fact]
    public async Task AModelOutsideTheGrant_IsRefusedAndNotSubstituted()
    {
        using var factory = new GatewayFactory(fixture);
        // SPEC §16.3: an unsupported mode or capability is an explicit error, never a quiet swap.
        var grant = await factory.MintAsync(allowedModels: ["deepseek-v4.1-flash:cloud"]);
        using var agent = factory.CreateAgentClient(grant.Token);

        using var response = await agent.PostAsync(
            "/v1/chat/completions",
            GatewayFactory.ChatRequest(model: "other-model"));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty(factory.Provider.Calls);

        var error = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(
            nameof(ModelAccessDenial.ModelNotAllowed),
            error.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public async Task AnExpiredToken_IsRefused()
    {
        using var factory = new GatewayFactory(fixture);
        var grant = await factory.MintAsync();
        factory.Clock.Advance(TimeSpan.FromMinutes(61));
        using var agent = factory.CreateAgentClient(grant.Token);

        using var response = await agent.PostAsync("/v1/chat/completions", GatewayFactory.ChatRequest());

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(factory.Provider.Calls);
    }

    [Fact]
    public async Task ARevokedToken_IsRefusedEvenWhileItsRunIsAlive()
    {
        using var factory = new GatewayFactory(fixture);
        // SPEC LLM-04: revocation must not depend on agent state.
        var grant = await factory.MintAsync(attemptId: "attempt-revoke");
        using var operatorClient = factory.CreateClient();
        using var revoke = new HttpRequestMessage(
            HttpMethod.Delete,
            "/v1/attempt-grants/attempt-revoke");
        revoke.Headers.Add("Authorization", $"Bearer {GatewayFactory.OperatorToken}");
        using var revokeResponse = await operatorClient.SendAsync(revoke);
        Assert.Equal(HttpStatusCode.OK, revokeResponse.StatusCode);

        using var agent = factory.CreateAgentClient(grant.Token);
        using var response = await agent.PostAsync("/v1/chat/completions", GatewayFactory.ChatRequest());

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(factory.Provider.Calls);
    }

    [Fact]
    public async Task RevokingOneAttempt_LeavesAnotherAttemptsGrantUsable()
    {
        // Revocation is attempt-scoped. A shared registry makes it easy to revoke too much, which
        // would kill a concurrently running attempt's token for no reason. SPEC LLM-04.
        using var factory = new GatewayFactory(fixture);
        var revoked = await factory.MintAsync(attemptId: "attempt-to-revoke");
        var surviving = await factory.MintAsync(attemptId: "attempt-to-keep");

        using var operatorClient = factory.CreateClient();
        using var revoke = new HttpRequestMessage(
            HttpMethod.Delete,
            "/v1/attempt-grants/attempt-to-revoke");
        revoke.Headers.Add("Authorization", $"Bearer {GatewayFactory.OperatorToken}");
        using var revokeResponse = await operatorClient.SendAsync(revoke);
        Assert.Equal(HttpStatusCode.OK, revokeResponse.StatusCode);

        factory.Provider.RespondSuccess();

        using var revokedAgent = factory.CreateAgentClient(revoked.Token);
        using var revokedResponse = await revokedAgent.PostAsync(
            "/v1/chat/completions",
            GatewayFactory.ChatRequest());
        Assert.Equal(HttpStatusCode.Unauthorized, revokedResponse.StatusCode);

        using var survivingAgent = factory.CreateAgentClient(surviving.Token);
        using var survivingResponse = await survivingAgent.PostAsync(
            "/v1/chat/completions",
            GatewayFactory.ChatRequest());
        Assert.Equal(HttpStatusCode.OK, survivingResponse.StatusCode);
    }

    [Fact]
    public async Task TheRequestCap_StopsFurtherCalls()
    {
        using var factory = new GatewayFactory(fixture);
        var grant = await factory.MintAsync(attemptId: "attempt-cap", requestLimit: 2);
        using var agent = factory.CreateAgentClient(grant.Token);

        factory.Provider.RespondSuccess();
        factory.Provider.RespondSuccess();
        factory.Provider.RespondSuccess();

        var first = await agent.PostAsync("/v1/chat/completions", GatewayFactory.ChatRequest());
        var second = await agent.PostAsync("/v1/chat/completions", GatewayFactory.ChatRequest());
        var third = await agent.PostAsync("/v1/chat/completions", GatewayFactory.ChatRequest());

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, third.StatusCode);
        Assert.Equal(2, factory.Provider.Calls.Count);
    }

    [Fact]
    public async Task ARequestLargerThanTheBudget_IsRefusedBeforeForwarding()
    {
        using var factory = new GatewayFactory(fixture);
        // SPEC LLM-02, §15.2: reserve before forwarding; a refused request costs nothing upstream.
        var grant = await factory.MintAsync(attemptId: "attempt-small-budget", inputTokenLimit: 20);
        using var agent = factory.CreateAgentClient(grant.Token);

        using var response = await agent.PostAsync(
            "/v1/chat/completions",
            GatewayFactory.ChatRequest(maxTokens: 2048));

        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.Empty(factory.Provider.Calls);
    }

    [Fact]
    public async Task ABudgetReservationFromACrashedRequest_IsReleasedOnceItsHoldExpires()
    {
        // A request whose process died after reserving but before settling used to leak its budget
        // forever, shrinking the attempt's usable input for the rest of its TTL. Reserving now lives
        // on the claim, so the reservation is returned once the claim is genuinely abandoned — a
        // whole hold past its lease, not at the lease itself, because until then the request may
        // still be running and may still settle. See issue #15 and ADR-0017. This drives the store
        // the way the Gateway does around a crash: claim and reserve happen, neither settle nor end.
        using var factory = new GatewayFactory(fixture);
        var grant = await factory.MintAsync(attemptId: "attempt-crash", inputTokenLimit: 5_000);
        var hash = AttemptToken.Hash(grant.Token);
        var store = factory.Services.GetRequiredService<IGrantStore>();
        var lease = factory.Services.GetRequiredService<IOptions<GrantLeaseOptions>>().Value;
        var now = factory.Clock.GetUtcNow();

        // The abandoned request's reservation. It is well inside the limit on its own, but a second
        // request of the same size would not fit alongside it.
        var abandoned = await store.TryBeginRequestAsync(hash, now, 3_000, 500, CancellationToken.None);
        Assert.True(abandoned.IsAllowed);

        var whileHeld = await store.FindAsync(hash, CancellationToken.None);
        Assert.NotNull(whileHeld);
        Assert.Equal(3_000, whileHeld.Budget.OutstandingInputReservations);

        // Past the hold, a second request prunes and releases it, so a reservation of the same size
        // now fits and the leaked request slot is reclaimed too.
        var later = now + lease.LeaseDuration + lease.LapsedHoldDuration;
        var second = await store.TryBeginRequestAsync(hash, later, 3_000, 500, CancellationToken.None);
        Assert.True(second.IsAllowed);

        var afterRecovery = await store.FindAsync(hash, CancellationToken.None);
        Assert.NotNull(afterRecovery);
        Assert.Equal(3_000, afterRecovery.Budget.OutstandingInputReservations);
        Assert.Equal(1, afterRecovery.Budget.OutstandingRequestReservations);
    }

    [Fact]
    public async Task ReportedUsage_IsSettledAgainstTheBudget()
    {
        using var factory = new GatewayFactory(fixture);
        var grant = await factory.MintAsync(attemptId: "attempt-usage");
        using var agent = factory.CreateAgentClient(grant.Token);
        factory.Provider.RespondSuccess(promptTokens: 1_234, completionTokens: 56);

        using var response = await agent.PostAsync("/v1/chat/completions", GatewayFactory.ChatRequest());
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var store = factory.Services.GetRequiredService<IGrantStore>();
        var session = await store.FindAsync(AttemptToken.Hash(grant.Token), CancellationToken.None);
        Assert.NotNull(session);
        Assert.Equal(1_234, session.Budget.ActualInputTokens);
        Assert.Equal(56, session.Budget.ActualOutputTokens);
        Assert.Equal(0, session.Budget.OutstandingInputReservations);
        Assert.False(session.Budget.HasUnknownUsage);
    }

    [Fact]
    public async Task MissingUsage_IsHeldAtTheReservedAmount_AndSurfacedAsUnknown()
    {
        using var factory = new GatewayFactory(fixture);
        // SPEC LLM-03: unknown usage is never treated as free.
        var grant = await factory.MintAsync(attemptId: "attempt-unknown-usage");
        using var agent = factory.CreateAgentClient(grant.Token);
        factory.Provider.RespondWithoutUsage();

        using var response = await agent.PostAsync("/v1/chat/completions", GatewayFactory.ChatRequest());
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var session = await factory.Services.GetRequiredService<IGrantStore>()
            .FindAsync(AttemptToken.Hash(grant.Token), CancellationToken.None);
        Assert.NotNull(session);
        Assert.True(session.Budget.HasUnknownUsage);
        Assert.True(session.Budget.ActualInputTokens > 0);
        Assert.Equal(0, session.Budget.OutstandingInputReservations);
    }

    [Fact]
    public async Task AProviderTransportFailure_ChargesTheReservationRatherThanReturningIt()
    {
        using var factory = new GatewayFactory(fixture);
        // SPEC LLM-04, LLM-03, ADR-0016: a dropped connection does not prove the provider stopped
        // billing, so the reservation it was handed is spent rather than returned to the budget.
        var grant = await factory.MintAsync(attemptId: "attempt-provider-down");
        using var agent = factory.CreateAgentClient(grant.Token);
        factory.Provider.Throw(new HttpRequestException("connection reset"));

        using var response = await agent.PostAsync("/v1/chat/completions", GatewayFactory.ChatRequest());

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);

        var session = await factory.Services.GetRequiredService<IGrantStore>()
            .FindAsync(AttemptToken.Hash(grant.Token), CancellationToken.None);
        Assert.NotNull(session);
        // Charged at the reserved worst case: the input estimate plus the output cap, as actual
        // usage, and nothing left outstanding.
        Assert.True(session.Budget.ActualInputTokens > 0);
        Assert.Equal(1_024, session.Budget.ActualOutputTokens);
        Assert.Equal(1, session.Budget.ActualRequests);
        Assert.Equal(0, session.Budget.OutstandingInputReservations);
        Assert.Equal(0, session.Budget.OutstandingOutputReservations);
        Assert.False(session.Budget.HasUnknownUsage);
    }

    [Fact]
    public async Task AProviderTimeout_IsAProviderErrorNotAClientCancel()
    {
        // HttpClient's own timeout cancels the call while the caller is still connected. Treating it
        // as a cancel would both mislabel the spend and rethrow an exception the endpoint cannot
        // answer with.
        using var factory = new GatewayFactory(fixture);
        var grant = await factory.MintAsync(attemptId: "attempt-provider-timeout");
        using var agent = factory.CreateAgentClient(grant.Token);
        factory.Provider.Throw(new TaskCanceledException("the request timed out", new TimeoutException()));

        using var response = await agent.PostAsync(
            "/v1/chat/completions", GatewayFactory.ChatRequest());

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);

        var records = await factory.Services.GetRequiredService<IUsageRecorder>()
            .ReadAsync("attempt-provider-timeout", CancellationToken.None);
        var record = Assert.Single(records);
        Assert.Equal(ModelRequestStatus.ProviderError, record.Status);
        Assert.True(record.UsageEstimated);
    }

    [Fact]
    public async Task AnUnexpectedFailureAfterForwarding_ChargesTheReservationRatherThanReleasingIt()
    {
        // The conservative rule must not depend on naming every exception. Once the provider has
        // been handed the request, an error the Gateway did not anticipate is charged at the
        // reservation, never returned as unused. This is the disposal-time backstop.
        using var factory = new GatewayFactory(fixture);
        var grant = await factory.MintAsync(attemptId: "attempt-unexpected");
        using var agent = factory.CreateAgentClient(grant.Token);
        factory.Provider.Throw(new InvalidOperationException("unexpected provider client fault"));

        using var response = await agent.PostAsync("/v1/chat/completions", GatewayFactory.ChatRequest());

        var session = await factory.Services.GetRequiredService<IGrantStore>()
            .FindAsync(AttemptToken.Hash(grant.Token), CancellationToken.None);
        Assert.NotNull(session);
        Assert.Empty(session.InFlight.Leases);
        Assert.Equal(1, session.Budget.ActualRequests);
        Assert.Equal(0, session.Budget.OutstandingInputReservations);
        Assert.Equal(1_024, session.Budget.ActualOutputTokens);
    }

    [Fact]
    public async Task ACancelledInFlightRequest_ChargesTheReservationRatherThanReleasingIt()
    {
        // Issue #12. The client disconnects while the provider call is in flight. The reservation is
        // the only evidence of what the provider may have billed, so it is charged and not returned.
        // The failure mode this catches: the old path settled with null observations, which released
        // the reservation and re-added it, so a cancelled request could cost less than a settled one.
        using var factory = new GatewayFactory(fixture);
        var grant = await factory.MintAsync(attemptId: "attempt-cancel");
        using var agent = factory.CreateAgentClient(grant.Token);
        factory.Provider.RespondSuccess(promptTokens: 1, completionTokens: 1);
        factory.Provider.BlockUntilReleased();

        using var cancellation = new CancellationTokenSource();
        var forwarded = agent.PostAsync("/v1/chat/completions", GatewayFactory.ChatRequest(), cancellation.Token);
        await factory.Provider.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);

        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => forwarded);

        var hash = AttemptToken.Hash(grant.Token);
        var store = factory.Services.GetRequiredService<IGrantStore>();
        var charged = await WaitForActualUsageAsync(store, hash);

        // Charged at the reserved worst case: the input estimate plus the output cap, as actual
        // usage, and nothing left outstanding. A cancelled or failed call is a known worst case,
        // not unknown spend — the provider was handed the request, it just did not answer.
        Assert.True(charged.ActualInputTokens > 0);
        Assert.Equal(1_024, charged.ActualOutputTokens);
        Assert.Equal(1, charged.ActualRequests);
        Assert.Equal(0, charged.OutstandingInputReservations);
        Assert.Equal(0, charged.OutstandingOutputReservations);

        // The bug: a cancelled request must not be cheaper than a comparable settled one that
        // reported less than it reserved. Settle the identical body with a tiny reported usage and
        // compare the ledgers.
        using var second = new GatewayFactory(fixture);
        var settledGrant = await second.MintAsync(attemptId: "attempt-cancel-baseline");
        using var secondAgent = second.CreateAgentClient(settledGrant.Token);
        second.Provider.RespondSuccess(promptTokens: 1, completionTokens: 1);
        using var settledResponse = await secondAgent.PostAsync("/v1/chat/completions", GatewayFactory.ChatRequest());
        Assert.Equal(HttpStatusCode.OK, settledResponse.StatusCode);

        var settled = await second.Services.GetRequiredService<IGrantStore>()
            .FindAsync(AttemptToken.Hash(settledGrant.Token), CancellationToken.None);
        Assert.NotNull(settled);
        Assert.True(
            charged.CommittedInputTokens >= settled.Budget.CommittedInputTokens,
            "A cancelled request must not be charged less input than a settled one against the same body.");
        Assert.True(
            charged.CommittedOutputTokens >= settled.Budget.CommittedOutputTokens,
            "A cancelled request must not be charged less output than a settled one against the same body.");
    }

    [Fact]
    public async Task ARequestWhoseLeaseLapsesMidFlight_IsStillChargedWhenItSettles()
    {
        // Issue #15, driven through the booted pipeline. The provider is blocked, so the request is
        // genuinely still running. The clock is then advanced past the request's lease, so the
        // heartbeat's next beat finds the claim dead and stops renewing it. A second claim prunes the
        // lapsed row, and only then does the provider answer. Before the fix the prune returned the
        // reservation and the settle found no row, so the reported usage was dropped and the ledger
        // showed zero. The invariant this asserts: the ledger shows the reported usage or the
        // reservation — never nothing.
        using var factory = new GatewayFactory(fixture);
        var grant = await factory.MintAsync(attemptId: "attempt-lapsed-lease");
        factory.Provider.RespondSuccess(promptTokens: 1_234, completionTokens: 56);
        factory.Provider.BlockUntilReleased();
        using var agent = factory.CreateAgentClient(grant.Token);

        var hash = AttemptToken.Hash(grant.Token);
        var store = factory.Services.GetRequiredService<IGrantStore>();
        var lease = factory.Services.GetRequiredService<IOptions<GrantLeaseOptions>>().Value;

        var forwarded = agent.PostAsync("/v1/chat/completions", GatewayFactory.ChatRequest());
        await factory.Provider.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);

        // Let the reservation exist before the clock moves, so the second claim below prunes a row
        // that really holds budget.
        await WaitForOutstandingReservationAsync(store, hash);

        // Jump a whole lease plus a beat, so the request's claim expires and the next beat cannot
        // renew it. A second claim from another holder — here the same store, standing in for a
        // retry, a tool-call loop, or the finalization request — then prunes the lapsed row.
        factory.Clock.Advance(lease.LeaseDuration + lease.HeartbeatInterval);
        var second = await store.TryBeginRequestAsync(
            hash, factory.Clock.GetUtcNow(), 0, 0, CancellationToken.None);
        Assert.True(second.IsAllowed);
        await store.EndRequestAsync(hash, second.ClaimId!, CancellationToken.None);

        // The reservation survived the prune: it is held, not returned, because the request may
        // still report usage. That is the fix; releasing it here is the bug.
        var held = await store.FindAsync(hash, CancellationToken.None);
        Assert.NotNull(held);
        Assert.True(
            held.Budget.OutstandingInputReservations > 0,
            "The lapsed claim's reservation was returned before its request could settle.");

        factory.Provider.Release();
        using var response = await forwarded;
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        // The settle now finds the row the prune kept and charges the provider's usage.
        var charged = await WaitForActualUsageAsync(store, hash);
        Assert.Equal(1_234, charged.ActualInputTokens);
        Assert.Equal(56, charged.ActualOutputTokens);
        Assert.Equal(1, charged.ActualRequests);
        Assert.Equal(0, charged.OutstandingInputReservations);
        Assert.False(charged.HasUnknownUsage);
    }

    /// <summary>
    /// Waits until a reservation is visible in the ledger, so a test can advance the clock knowing
    /// the claim row exists rather than racing the request thread.
    /// </summary>
    private static async Task WaitForOutstandingReservationAsync(IGrantStore store, string hash)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            var snapshot = await store.FindAsync(hash, CancellationToken.None);
            if (snapshot is not null && snapshot.Budget.OutstandingInputReservations > 0)
            {
                return;
            }

            await Task.Delay(20);
        }

        throw new InvalidOperationException("The request never reserved budget.");
    }

    /// <summary>
    /// Waits until the ledger shows the cancelled request's charge. The charge is written on the
    /// server after the client observes the cancellation, so this polls rather than assuming the two
    /// are ordered.
    /// </summary>
    private static async Task<RunBudgetState> WaitForActualUsageAsync(IGrantStore store, string hash)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            var snapshot = await store.FindAsync(hash, CancellationToken.None);
            if (snapshot is not null && snapshot.Budget.ActualRequests > 0)
            {
                return snapshot.Budget;
            }

            await Task.Delay(20);
        }

        var final = await store.FindAsync(hash, CancellationToken.None);
        if (final is null || final.Budget.ActualRequests == 0)
        {
            throw new InvalidOperationException(
                $"The cancelled request was never charged. Ledger: {final?.Budget}");
        }

        return final.Budget;
    }

    [Fact]
    public async Task TheOutputCap_IsClampedToTheConfiguredMaximum()
    {
        using var factory = new GatewayFactory(fixture);
        // SPEC LLM-02: constrain maximum output where the provider supports it.
        var grant = await factory.MintAsync(attemptId: "attempt-clamp");
        using var agent = factory.CreateAgentClient(grant.Token);
        factory.Provider.RespondSuccess();

        using var response = await agent.PostAsync(
            "/v1/chat/completions",
            GatewayFactory.ChatRequest(maxTokens: 999_999));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var call = Assert.Single(factory.Provider.Calls);
        Assert.Equal(2_048, FakeProviderClient.MaxOutputTokensOf(call));
    }

    [Fact]
    public async Task OnlyOneRequestPerAttemptIsInFlightForThePoC()
    {
        using var factory = new GatewayFactory(fixture);
        // SPEC LLM-01: the concurrency cap is per attempt, not per connection.
        var grant = await factory.MintAsync(attemptId: "attempt-concurrency");
        var store = factory.Services.GetRequiredService<IGrantStore>();
        var hash = AttemptToken.Hash(grant.Token);
        var now = factory.Clock.GetUtcNow();

        var first = await store.TryBeginRequestAsync(hash, now, 0, 0, CancellationToken.None);
        var second = await store.TryBeginRequestAsync(hash, now, 0, 0, CancellationToken.None);

        Assert.True(first.IsAllowed);
        Assert.Equal(ModelAccessDenial.ConcurrencyLimitReached, second.Denial);

        await store.EndRequestAsync(hash, first.ClaimId!, CancellationToken.None);
        Assert.True((await store.TryBeginRequestAsync(hash, now, 0, 0, CancellationToken.None)).IsAllowed);
    }

    [Fact]
    public async Task ARequestBlockedAtTheProvider_KeepsRenewingItsLease()
    {
        // The end-to-end false-positive case. While a request is genuinely running, the Gateway
        // renews its lease, so advancing time past more than one lease window does not let a second
        // request in. This exercises the heartbeat in GatewayService, not just the store. SPEC §15.2.
        using var factory = new GatewayFactory(fixture);
        var grant = await factory.MintAsync(attemptId: "attempt-heartbeat");
        factory.Provider.RespondSuccess();
        factory.Provider.BlockUntilReleased();
        using var agent = factory.CreateAgentClient(grant.Token);

        var forwarded = agent.PostAsync("/v1/chat/completions", GatewayFactory.ChatRequest());
        await factory.Provider.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);

        var hash = AttemptToken.Hash(grant.Token);
        var store = factory.Services.GetRequiredService<IGrantStore>();
        var lease = factory.Services.GetRequiredService<IOptions<GrantLeaseOptions>>().Value;

        // Advance the clock one heartbeat at a time for longer than a whole lease window, waiting
        // for the stored expiry to move each time. That makes the assertion depend on the renewal
        // having happened, not on a fixed sleep, and guarantees more than one lease window elapses.
        var beats = (int)(lease.LeaseDuration / lease.HeartbeatInterval) + 2;
        for (var i = 0; i < beats; i++)
        {
            var before = await LiveExpiryAsync(store, hash);
            factory.Clock.Advance(lease.HeartbeatInterval);
            var renewed = await WaitForExpiryBeyondAsync(store, hash, before);
            Assert.True(renewed, "The heartbeat did not renew the lease while the request was running.");
        }

        // More than a whole lease window has now passed since the claim, but the heartbeat kept it
        // alive, so a second request is still refused. Without the heartbeat the lease would have
        // lapsed here and this would be allowed.
        var whileRunning = await store.TryBeginRequestAsync(hash, factory.Clock.GetUtcNow(), 0, 0, CancellationToken.None);
        Assert.Equal(ModelAccessDenial.ConcurrencyLimitReached, whileRunning.Denial);

        factory.Provider.Release();
        using var response = await forwarded;
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        // Released in the finally, so the slot is free again.
        Assert.True((await store.TryBeginRequestAsync(hash, factory.Clock.GetUtcNow(), 0, 0, CancellationToken.None)).IsAllowed);
    }

    private static async Task<DateTimeOffset> LiveExpiryAsync(IGrantStore store, string hash)
    {
        var snapshot = await store.FindAsync(hash, CancellationToken.None);
        return Assert.Single(snapshot!.InFlight.Leases).ExpiresAt;
    }

    private static async Task<bool> WaitForExpiryBeyondAsync(
        IGrantStore store,
        string hash,
        DateTimeOffset previous)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            if (await LiveExpiryAsync(store, hash) > previous)
            {
                return true;
            }

            await Task.Delay(20);
        }

        return false;
    }

    [Fact]
    public async Task AForwardedResponse_ReportsTheRemainingBudgetWithoutIdentifyingTheProvider()
    {
        // SPEC LLM-03: a caller can slow down before it is refused; the header names no credential.
        using var factory = new GatewayFactory(fixture);
        var grant = await factory.MintAsync(attemptId: "attempt-headers");
        using var agent = factory.CreateAgentClient(grant.Token);
        factory.Provider.RespondSuccess(promptTokens: 100, completionTokens: 10);

        using var response = await agent.PostAsync("/v1/chat/completions", GatewayFactory.ChatRequest());
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        Assert.True(response.Headers.Contains("X-ForgeFleet-Remaining-Input-Tokens"));
        Assert.True(response.Headers.Contains("X-ForgeFleet-Remaining-Output-Tokens"));

        var headers = string.Join("\n", response.Headers.Select(h => $"{h.Key}: {string.Join(",", h.Value)}"));
        Assert.DoesNotContain(GatewayFactory.ProviderApiKey, headers, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UsageRecords_ExcludePromptAndResponseBodies()
    {
        using var factory = new GatewayFactory(fixture);
        // SPEC LLM-05: record identity, model, usage, latency, status; not content.
        var grant = await factory.MintAsync(attemptId: "attempt-records");
        using var agent = factory.CreateAgentClient(grant.Token);
        factory.Provider.RespondSuccess();

        using var response = await agent.PostAsync("/v1/chat/completions", GatewayFactory.ChatRequest());
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var operatorClient = factory.CreateClient();
        using var usage = new HttpRequestMessage(HttpMethod.Get, "/v1/usage/attempt-records");
        usage.Headers.Add("Authorization", $"Bearer {GatewayFactory.OperatorToken}");
        using var usageResponse = await operatorClient.SendAsync(usage);
        usageResponse.EnsureSuccessStatusCode();

        var body = await usageResponse.Content.ReadAsStringAsync();
        Assert.Contains("Succeeded", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\"ping\"", body, StringComparison.Ordinal);
        Assert.DoesNotContain("hello", body, StringComparison.Ordinal);
        Assert.DoesNotContain(GatewayFactory.ProviderApiKey, body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UsageIsVisibleToASecondGatewayInstance()
    {
        // The rule AGENTS.md states: request state lives in PostgreSQL, so a record written on one
        // instance must be readable on another. An in-process recorder passes the single-instance
        // test above and fails this one, which is why it exists. SPEC LLM-05, ADR-0011.
        using var writer = new GatewayFactory(fixture);
        var grant = await writer.MintAsync(attemptId: "attempt-shared-usage");
        using var agent = writer.CreateAgentClient(grant.Token);
        writer.Provider.RespondSuccess(promptTokens: 31, completionTokens: 7);

        using var response = await agent.PostAsync("/v1/chat/completions", GatewayFactory.ChatRequest());
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        // A separate host against the same database; nothing is shared except PostgreSQL.
        using var reader = new GatewayFactory(fixture);
        using var operatorClient = reader.CreateClient();
        using var usage = new HttpRequestMessage(HttpMethod.Get, "/v1/usage/attempt-shared-usage");
        usage.Headers.Add("Authorization", $"Bearer {GatewayFactory.OperatorToken}");
        using var usageResponse = await operatorClient.SendAsync(usage);
        usageResponse.EnsureSuccessStatusCode();

        // The Gateway writes enums as names, so the reader has to agree or every status fails.
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        options.Converters.Add(new JsonStringEnumConverter());
        var records = await usageResponse.Content.ReadFromJsonAsync<ModelRequestRecord[]>(options);
        var record = Assert.Single(records!);
        Assert.Equal(31, record.InputTokens);
        Assert.Equal(7, record.OutputTokens);
        Assert.False(record.UsageEstimated);
        Assert.Equal(ModelRequestStatus.Succeeded, record.Status);
    }

    [Fact]
    public async Task UnknownAttemptUsage_IsAnEmptyListNotAnError()
    {
        using var factory = new GatewayFactory(fixture);
        using var operatorClient = factory.CreateClient();
        using var usage = new HttpRequestMessage(HttpMethod.Get, "/v1/usage/never-metered");
        usage.Headers.Add("Authorization", $"Bearer {GatewayFactory.OperatorToken}");

        using var response = await operatorClient.SendAsync(usage);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        options.Converters.Add(new JsonStringEnumConverter());
        Assert.Empty((await response.Content.ReadFromJsonAsync<ModelRequestRecord[]>(options))!);
    }

    [Fact]
    public async Task TheFinalizationReserve_IsReachableOnlyWithTheFinalizationToken()
    {
        // Issue #15's adjacent finding, end to end through the operator and wire surfaces. An
        // attempt minted with a small ceiling has its finalization reserve subtracted from ordinary
        // usable budget, and the ordinary token is refused before reaching it. The operator then
        // mints the finalization token on the transition to finalizing, revokes ordinary access, and
        // the same request succeeds — so the reserve is neither spent by the agent nor stuck unspent.
        // SPEC §15.2, ADR-0018.
        using var factory = new GatewayFactory(fixture);
        factory.Provider.RespondSuccess();

        var ordinary = await factory.MintAsync(
            attemptId: "attempt-finalize", inputTokenLimit: 5_000, outputTokenLimit: 2_200);
        Assert.Equal(GrantScope.Ordinary, ordinary.Scope);
        using var agent = factory.CreateAgentClient(ordinary.Token);

        // The reserve is min(policy, ceiling/10) = 220 output, leaving 1,980 usable. The request
        // below reserves the test clamp of 2,048 output, which therefore cannot fit for the agent.
        using var refused = await agent.PostAsync(
            "/v1/chat/completions",
            GatewayFactory.ChatRequest(maxTokens: 2_048));
        Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
        Assert.Empty(factory.Provider.Calls);

        // The trusted operator mints the finalization credential, then withdraws ordinary access.
        var finalization = await factory.MintAsync(
            attemptId: "attempt-finalize",
            inputTokenLimit: 5_000,
            outputTokenLimit: 2_200,
            scope: GrantScope.Finalization);
        Assert.Equal(GrantScope.Finalization, finalization.Scope);

        using var operatorClient = factory.CreateClient();
        using var revoke = new HttpRequestMessage(
            HttpMethod.Delete,
            "/v1/attempt-grants/attempt-finalize?scope=Ordinary");
        revoke.Headers.Add("Authorization", $"Bearer {GatewayFactory.OperatorToken}");
        using var revoked = await operatorClient.SendAsync(revoke);
        Assert.Equal(HttpStatusCode.OK, revoked.StatusCode);

        using var finalizingAgent = factory.CreateAgentClient(finalization.Token);
        using var allowed = await finalizingAgent.PostAsync(
            "/v1/chat/completions",
            GatewayFactory.ChatRequest(maxTokens: 2_048));
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);

        // Ordinary access is gone: the transition replaced it rather than adding to it.
        using var replaced = await agent.PostAsync(
            "/v1/chat/completions",
            GatewayFactory.ChatRequest(maxTokens: 100));
        Assert.Equal(HttpStatusCode.Unauthorized, replaced.StatusCode);

        // One ledger: the finalization spend is visible on the attempt, and it is the same row the
        // ordinary credential was minted against rather than a second budget. SPEC §15.2.
        var store = factory.Services.GetRequiredService<IGrantStore>();
        var session = await store.FindAsync(AttemptToken.Hash(finalization.Token), CancellationToken.None);
        Assert.NotNull(session);
        Assert.Equal("attempt-finalize", session.Grant.AttemptId);
        Assert.Equal(1, session.Budget.ActualRequests);
    }

    [Fact]
    public async Task AFinalizingRun_IsNotRefusedBecauseItsOrdinaryRequestCapIsSpent()
    {
        // Issue #17 on the realistic path. SPEC §11.2 routes Running → Finalizing on the soft limit,
        // and the request cap is a whole-attempt budget, so an attempt that reaches a soft limit has
        // very likely spent it. Before this fix the finalization credential was minted successfully
        // and then refused every request with RequestLimitReached, which made the reserve reachable
        // only in tests that spent token budget alone. Here the ordinary token is left unrevoked on
        // purpose: the refusal that follows must come from the spent cap, not from revocation.
        // SPEC §15.2, ADR-0019.
        using var factory = new GatewayFactory(fixture);
        factory.Provider.RespondSuccess();
        factory.Provider.RespondSuccess();
        factory.Provider.RespondSuccess();

        var ordinary = await factory.MintAsync(attemptId: "attempt-17", requestLimit: 2);
        using var agent = factory.CreateAgentClient(ordinary.Token);

        var first = await agent.PostAsync("/v1/chat/completions", GatewayFactory.ChatRequest());
        var second = await agent.PostAsync("/v1/chat/completions", GatewayFactory.ChatRequest());
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);

        // The agent is at its cap and still refused, exactly as before this change.
        using var capped = await agent.PostAsync("/v1/chat/completions", GatewayFactory.ChatRequest());
        Assert.Equal(HttpStatusCode.TooManyRequests, capped.StatusCode);

        // The operator mints the finalization credential with its own allowance.
        var finalization = await factory.MintAsync(
            attemptId: "attempt-17",
            requestLimit: 2,
            scope: GrantScope.Finalization);
        Assert.Equal(GrantScope.Finalization, finalization.Scope);

        using var finalizingAgent = factory.CreateAgentClient(finalization.Token);
        using var allowed = await finalizingAgent.PostAsync(
            "/v1/chat/completions",
            GatewayFactory.ChatRequest());
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);

        // Ordinary access is unchanged: the agent cannot raise its own request allowance by holding
        // a second token, because the ordinary credential's counter is still at its own cap.
        using var stillCapped = await agent.PostAsync("/v1/chat/completions", GatewayFactory.ChatRequest());
        Assert.Equal(HttpStatusCode.TooManyRequests, stillCapped.StatusCode);

        // One ledger: three requests in total — two ordinary, one finalization — on the single row.
        var store = factory.Services.GetRequiredService<IGrantStore>();
        var session = await store.FindAsync(AttemptToken.Hash(finalization.Token), CancellationToken.None);
        Assert.NotNull(session);
        Assert.Equal(3, session.RequestsUsed);
    }

    [Fact]
    public async Task AFinalizationMintsRequestAllowance_TakesEffectRatherThanBeingDiscarded()
    {
        // The other half of issue #17: the finalization mint's RequestLimit used to be clamped and
        // then dropped, because attaching to an existing ledger skipped the grant upsert. The number
        // the caller asked for never bounded anything. It now bounds that credential's own requests.
        // SPEC §15.2, ADR-0019.
        using var factory = new GatewayFactory(fixture);
        factory.Provider.RespondSuccess();
        factory.Provider.RespondSuccess();

        await factory.MintAsync(attemptId: "attempt-17-allowance");
        var finalization = await factory.MintAsync(
            attemptId: "attempt-17-allowance",
            requestLimit: 1,
            scope: GrantScope.Finalization);

        Assert.Equal(1, finalization.RequestLimit);

        using var finalizingAgent = factory.CreateAgentClient(finalization.Token);
        var first = await finalizingAgent.PostAsync("/v1/chat/completions", GatewayFactory.ChatRequest());
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);

        // The allowance the operator asked for is honoured: the second request is refused.
        using var second = await finalizingAgent.PostAsync("/v1/chat/completions", GatewayFactory.ChatRequest());
        Assert.Equal(HttpStatusCode.TooManyRequests, second.StatusCode);
        Assert.Single(factory.Provider.Calls);
    }

    [Fact]
    public async Task AnUnknownRevokeScope_IsRefusedRatherThanTreatedAsRevokeEverything()
    {
        // SPEC §16.3: an unsupported value is an explicit error, never a quiet substitution. Quietly
        // widening a revoke to "everything" would kill finalization a caller meant to keep.
        using var factory = new GatewayFactory(fixture);
        await factory.MintAsync(attemptId: "attempt-bad-scope");
        using var operatorClient = factory.CreateClient();
        using var revoke = new HttpRequestMessage(
            HttpMethod.Delete,
            "/v1/attempt-grants/attempt-bad-scope?scope=Everything");
        revoke.Headers.Add("Authorization", $"Bearer {GatewayFactory.OperatorToken}");

        using var response = await operatorClient.SendAsync(revoke);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }
}
