namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// A Control Plane configured to mint must refuse to start without usable Gateway coordinates. The
/// alternative — start, then answer every lease claim with a 503 because each mint is unauthorized — is
/// the silent degradation SPEC §19 rules out. The check is eager, in host construction, so it runs
/// before any request. SPEC §19.
/// </summary>
[Collection(StartupValidationCollection.Name)]
public sealed class GatewayConfigurationTests
{
    // This class builds hosts only to prove startup validation fails, and never opens a connection (the
    // configuration is rejected before any request). It needs a connection string, not a running database,
    // so it uses a fixed, unreachable one and skips the Postgres fixture entirely: sharing that fixture's
    // container with the endpoint classes let a host that failed validation race a fixture container being
    // created for another class, which surfaced as "the object is already disposed" instead of the
    // validation message. It also passes ProjectScopingOptions.NoClaim, because the factory otherwise
    // seeds a project row while building the host — a database round-trip this test must not make, and
    // the remaining way a host built here could reach a connection it is not supposed to need. SPEC §19.
    private const string UnreachableConnection =
        "Host=127.0.0.1;Port=1;Database=unused;Username=unused;Password=unused;Timeout=1";

    [Fact]
    public void EnabledWithoutOperatorToken_FailsAtStartup()
    {
        using var factory = new ControlPlaneFactory(
            UnreachableConnection,
            extraSettings: new Dictionary<string, string?>
            {
                ["LlmGateway:Enabled"] = "true",
                ["LlmGateway:BaseUrl"] = "http://localhost:5099/",
            },
            scoping: ProjectScopingOptions.NoClaim);

        // Build the host rather than start a test server. The rule under test is startup validation, which
        // runs during host construction; going through `CreateClient` adds the HTTP server to the path and
        // makes a server problem look like a validation failure.
        var exception = Assert.ThrowsAny<Exception>(() => _ = factory.Services);
        // Assert.True rather than Assert.Contains so a failure prints the whole chain: Assert.Contains
        // truncates the actual value, which hides which object a startup failure mentions.
        Assert.True(
            Flatten(exception).Contains("LlmGateway:OperatorToken", StringComparison.Ordinal),
            Flatten(exception));
    }

    [Fact]
    public void EnabledWithRelativeBaseUrl_FailsAtStartup()
    {
        using var factory = new ControlPlaneFactory(
            UnreachableConnection,
            extraSettings: new Dictionary<string, string?>
            {
                ["LlmGateway:Enabled"] = "true",
                ["LlmGateway:BaseUrl"] = "not-a-url",
                ["LlmGateway:OperatorToken"] = "operator-test-token",
            },
            scoping: ProjectScopingOptions.NoClaim);

        var exception = Assert.ThrowsAny<Exception>(() => _ = factory.Services);
        Assert.True(
            Flatten(exception).Contains("absolute LlmGateway:BaseUrl", StringComparison.Ordinal),
            Flatten(exception));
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
