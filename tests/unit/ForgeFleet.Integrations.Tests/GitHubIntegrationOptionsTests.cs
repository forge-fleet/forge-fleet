using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace ForgeFleet.Integrations.Tests;

/// <summary>
/// A host configured to mint must refuse to start without usable App credentials. Starting and then failing the
/// first claim is the silent degradation SPEC §19 rules out, so this is checked at construction. SPEC §19, ADR-0039.
/// </summary>
public sealed class GitHubIntegrationOptionsTests
{
    private static string ValidKey() => Convert.ToBase64String(new byte[32]);

    private static IConfiguration Configuration(params (string Key, string Value)[] settings) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(settings.Select(s => new KeyValuePair<string, string?>(s.Key, s.Value)))
            .Build();

    [Fact]
    public void Disabled_needs_no_coordinates()
    {
        var options = new GitHubIntegrationOptions { Enabled = false };

        Assert.Empty(options.Validate());
    }

    [Fact]
    public void Enabled_with_every_coordinate_validates()
    {
        var options = Options();

        Assert.Empty(options.Validate());
    }

    [Fact]
    public void Enabled_without_an_app_id_is_a_problem()
    {
        var options = Options();
        options.App.AppId = null;

        Assert.Contains(options.Validate(), problem => problem.Contains("AppId", StringComparison.Ordinal));
    }

    [Fact]
    public void Enabled_without_a_numeric_installation_id_is_a_problem()
    {
        var options = Options();
        options.App.InstallationId = "not-numeric";

        Assert.Contains(options.Validate(), problem => problem.Contains("InstallationId", StringComparison.Ordinal));
    }

    [Fact]
    public void Enabled_without_a_private_key_path_is_a_problem()
    {
        var options = Options();
        options.App.PrivateKeyPath = null;

        Assert.Contains(options.Validate(), problem => problem.Contains("PrivateKeyPath", StringComparison.Ordinal));
    }

    [Fact]
    public void Enabled_with_a_relative_api_base_is_a_problem()
    {
        var options = Options();
        options.App.ApiBaseUrl = "not-a-url";

        Assert.Contains(options.Validate(), problem => problem.Contains("ApiBaseUrl", StringComparison.Ordinal));
    }

    [Fact]
    public void Enabled_without_a_sealing_key_is_a_problem()
    {
        var options = Options();
        options.TokenSealingKey = null;

        Assert.Contains(options.Validate(), problem => problem.Contains("TokenSealingKey", StringComparison.Ordinal));
    }

    [Fact]
    public void A_sealing_key_of_the_wrong_length_is_a_problem()
    {
        var options = Options();
        options.TokenSealingKey = Convert.ToBase64String(new byte[16]);

        Assert.Contains(options.Validate(), problem => problem.Contains("TokenSealingKey", StringComparison.Ordinal));
    }

    [Fact]
    public void The_host_refuses_to_start_when_enabled_without_coordinates()
    {
        // The rule is host construction, so this builds the container rather than calling Validate by hand.
        var services = new ServiceCollection();
        services.AddSingleton(Configuration(
            ("Integrations:GitHub:Enabled", "true"),
            ("Integrations:GitHub:App:ApiBaseUrl", "https://api.github.com")));

        services.AddGitHubIntegration(services.BuildServiceProvider().GetRequiredService<IConfiguration>());

        using var provider = services.BuildServiceProvider();
        var exception = Assert.ThrowsAny<Exception>(() => _ = provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<GitHubIntegrationOptions>>().Value);

        Assert.Contains("Integrations:GitHub", exception.Message, StringComparison.Ordinal);
    }

    private static GitHubIntegrationOptions Options() => new()
    {
        Enabled = true,
        App = new GitHubAppOptions
        {
            AppId = "123456",
            InstallationId = "7890",
            PrivateKeyPath = "/run/secrets/app.pem",
            ApiBaseUrl = "https://api.github.com",
        },
        TokenSealingKey = ValidKey(),
    };
}
