namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// A Control Plane configured to mint must refuse to start without usable GitHub App credentials. Starting and then
/// answering the first claim with a <c>503</c> is the silent degradation SPEC §19 rules out, so the rule is enforced
/// in host construction. SPEC §19, ADR-0039.
/// </summary>
[Collection(StartupValidationCollection.Name)]
public sealed class GitHubConfigurationTests
{
    // Hosts here exist only to prove startup validation fails, so they use a fixed unreachable connection string and
    // skip the Postgres fixture: nothing may reach the database before configuration is refused. SPEC §19.
    private const string UnreachableConnection =
        "Host=127.0.0.1;Port=1;Database=unused;Username=unused;Password=unused;Timeout=1";

    [Fact]
    public void EnabledWithoutAnAppId_FailsAtStartup()
    {
        using var factory = new ControlPlaneFactory(
            UnreachableConnection,
            extraSettings: new Dictionary<string, string?>
            {
                ["Integrations:GitHub:Enabled"] = "true",
                ["Integrations:GitHub:App:InstallationId"] = "7890",
                ["Integrations:GitHub:App:PrivateKeyPath"] = "/run/secrets/app.pem",
                ["Integrations:GitHub:TokenSealingKey"] = Convert.ToBase64String(new byte[32]),
            },
            scoping: ProjectScopingOptions.NoClaim);

        var exception = Assert.ThrowsAny<Exception>(() => _ = factory.Services);
        Assert.True(Flatten(exception).Contains("Integrations:GitHub", StringComparison.Ordinal), Flatten(exception));
    }

    [Fact]
    public void EnabledWithoutASealingKey_FailsAtStartup()
    {
        using var factory = new ControlPlaneFactory(
            UnreachableConnection,
            extraSettings: new Dictionary<string, string?>
            {
                ["Integrations:GitHub:Enabled"] = "true",
                ["Integrations:GitHub:App:AppId"] = "123456",
                ["Integrations:GitHub:App:InstallationId"] = "7890",
                ["Integrations:GitHub:App:PrivateKeyPath"] = "/run/secrets/app.pem",
            },
            scoping: ProjectScopingOptions.NoClaim);

        var exception = Assert.ThrowsAny<Exception>(() => _ = factory.Services);
        Assert.True(
            Flatten(exception).Contains("TokenSealingKey", StringComparison.Ordinal),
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
