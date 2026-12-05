using System.Net;
using ForgeFleet.Contracts.Llm;
using ForgeFleet.ControlPlane;

namespace ForgeFleet.ControlPlane.Tests;

public sealed class HttpLifecycleGatewayClientTests
{
    [Fact]
    public async Task RevokeNotFoundIsFailureRatherThanSuccessfulRevocation()
    {
        using var http = new HttpClient(new StatusHandler(HttpStatusCode.NotFound))
        {
            BaseAddress = new Uri("https://gateway.test"),
        };
        var client = new HttpLifecycleGatewayClient(
            http,
            new GatewayOptions { OperatorToken = "operator-test-token" });

        var revoked = await client.RevokeAsync("attempt-1", GrantScope.Ordinary, CancellationToken.None);

        Assert.False(revoked);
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
}
