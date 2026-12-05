namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// A Control Plane configured to mint must refuse to start without usable Gateway coordinates. The
/// alternative — start, then answer every lease claim with a 503 because each mint is unauthorised — is
/// the silent degradation SPEC §19 rules out. The check is eager, in host construction, so it runs
/// before any request. SPEC §19.
/// </summary>
public sealed class GatewayConfigurationTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>
{
    [Fact]
    public void EnabledWithoutOperatorToken_FailsAtStartup()
    {
        using var factory = new ControlPlaneFactory(
            fixture.ConnectionString,
            extraSettings: new Dictionary<string, string?>
            {
                ["LlmGateway:Enabled"] = "true",
                ["LlmGateway:BaseUrl"] = "http://localhost:5099/",
            });

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());
        Assert.Contains("LlmGateway:OperatorToken", Flatten(exception), StringComparison.Ordinal);
    }

    [Fact]
    public void EnabledWithRelativeBaseUrl_FailsAtStartup()
    {
        using var factory = new ControlPlaneFactory(
            fixture.ConnectionString,
            extraSettings: new Dictionary<string, string?>
            {
                ["LlmGateway:Enabled"] = "true",
                ["LlmGateway:BaseUrl"] = "not-a-url",
                ["LlmGateway:OperatorToken"] = "operator-test-token",
            });

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());
        Assert.Contains("absolute LlmGateway:BaseUrl", Flatten(exception), StringComparison.Ordinal);
    }

    private static string Flatten(Exception exception)
    {
        var messages = new System.Text.StringBuilder();
        for (var current = exception; current is not null; current = current.InnerException)
        {
            messages.AppendLine(current.Message);
        }

        return messages.ToString();
    }
}
