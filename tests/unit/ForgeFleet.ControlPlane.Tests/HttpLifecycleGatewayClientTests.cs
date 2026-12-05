using System.Net;
using ForgeFleet.Contracts.Llm;
using ForgeFleet.ControlPlane;

namespace ForgeFleet.ControlPlane.Tests;

public sealed class HttpLifecycleGatewayClientTests
{
    [Fact]
    public async Task RevokeNotFoundIsUnknownAndEmptyWithdrawnIsSuccess()
    {
        using var http = new HttpClient(new StatusHandler(HttpStatusCode.NotFound))
        {
            BaseAddress = new Uri("https://gateway.test"),
        };
        var client = new HttpLifecycleGatewayClient(
            http,
            new GatewayOptions { OperatorToken = "operator-test-token" });

        var unknown = await client.RevokeAttemptAsync("attempt-1", GrantScope.Ordinary, CancellationToken.None);
        Assert.False(unknown.AttemptFound);

        // A 200 with nothing withdrawn is the desired end state, not a failure: this is the Kill-during-
        // Finalizing case in which the ordinary scope was already revoked. SPEC §16.2, ADR-0026.
        using var foundHttp = new HttpClient(new JsonStatusHandler(HttpStatusCode.OK, "{\"revoked\":0}"))
        {
            BaseAddress = new Uri("https://gateway.test"),
        };
        var foundClient = new HttpLifecycleGatewayClient(
            foundHttp,
            new GatewayOptions { OperatorToken = "operator-test-token" });

        var nothingLive = await foundClient.RevokeAttemptAsync("attempt-1", scope: null, CancellationToken.None);
        Assert.True(nothingLive.AttemptFound);
        Assert.Equal(0, nothingLive.RevokedCount);
    }

    [Fact]
    public async Task Budget409IsBelowConsumedUsageAnd503IsUnavailable()
    {
        using var conflictHttp = new HttpClient(new StatusHandler(HttpStatusCode.Conflict))
        {
            BaseAddress = new Uri("https://gateway.test"),
        };
        var conflictClient = new HttpLifecycleGatewayClient(
            conflictHttp,
            new GatewayOptions { OperatorToken = "operator-test-token" });
        var conflict = await conflictClient.ExtendBudgetAsync("attempt-1", 1_000, 500, 10, 2, CancellationToken.None);

        using var unavailableHttp = new HttpClient(new StatusHandler(HttpStatusCode.ServiceUnavailable))
        {
            BaseAddress = new Uri("https://gateway.test"),
        };
        var unavailableClient = new HttpLifecycleGatewayClient(
            unavailableHttp,
            new GatewayOptions { OperatorToken = "operator-test-token" });
        var unavailable = await unavailableClient.ExtendBudgetAsync("attempt-1", 1_000, 500, 10, 2, CancellationToken.None);

        Assert.Equal(GatewayBudgetExtensionOutcome.BelowConsumedUsage, conflict);
        Assert.Equal(GatewayBudgetExtensionOutcome.Unavailable, unavailable);
    }

    private sealed class StatusHandler(HttpStatusCode status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status));
    }

    private sealed class JsonStatusHandler(HttpStatusCode status, string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json"),
            });
    }
}
