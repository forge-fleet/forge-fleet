using ForgeFleet.ControlPlane.GitHub;
using ForgeFleet.Integrations;
using Microsoft.Extensions.Options;

namespace ForgeFleet.ControlPlane;

/// <summary>
/// The Control Plane's two outbound credential clients: the GitHub App broker and the LLM Gateway's lifecycle client.
/// They are one extension because they share a shape — an option bag that is validated at startup, and a disabled
/// branch that never touches the network — and because keeping that shape in one place is what lets
/// <c>Program.cs</c> read as the list of the host's parts. ADR-0026, ADR-0039.
/// </summary>
internal static class TrustedClientRegistration
{
    public static WebApplicationBuilder AddTrustedClients(this WebApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        // Minting a GitHub App installation token is a library call, not a spawned CLI (ADR-0039). Enabled means
        // every coordinate is required and is validated at startup, so a host that cannot mint refuses to start
        // rather than answering every claim with a 503; disabled means a claim simply carries no installation token.
        // The client is chosen once from configuration, which cannot change after startup, so a scoped factory is
        // enough — and the disabled branch is a singleton that never touches the database context.
        builder.Services.AddGitHubIntegration(builder.Configuration);
        builder.Services.AddScoped<GitHubCredentialService>();
        builder.Services.AddScoped<IGitHubCredentialClient>(static sp =>
            sp.GetRequiredService<GitHubCredentialService>().Enabled
                ? new GitHubCredentialClient(sp.GetRequiredService<GitHubCredentialService>())
                : DisabledGitHubCredentialClient.Instance);

        // Bind and validate at startup rather than reading configuration at the top level: a Control Plane
        // configured to mint must refuse to start when its Gateway coordinates are absent or unusable, instead
        // of starting and answering every claim with 503 because each mint is unauthorized. ValidateOnStart
        // fails host construction, before the first request. SPEC §19.
        builder.Services
            .AddOptions<GatewayOptions>()
            .Bind(builder.Configuration.GetSection(GatewayOptions.SectionName))
            .Validate(
                static options => !options.Enabled
                    || (!string.IsNullOrWhiteSpace(options.OperatorToken)
                        && Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out _)),
                "LlmGateway:Enabled=true requires LlmGateway:OperatorToken and an absolute LlmGateway:BaseUrl.")
            .ValidateOnStart();
        builder.Services.AddSingleton(static sp => sp.GetRequiredService<IOptions<GatewayOptions>>().Value);
        builder.Services.AddSingleton(static sp =>
        {
            var options = sp.GetRequiredService<GatewayOptions>();
            var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            // With minting disabled the concrete client is never used, so BaseAddress stays unset; when it is
            // enabled, startup validation has already proved the URL absolute.
            if (options.Enabled)
            {
                client.BaseAddress = new Uri(options.BaseUrl!, UriKind.Absolute);
            }

            return client;
        });
        builder.Services.AddScoped<ILifecycleGatewayClient>(sp => sp.GetRequiredService<GatewayOptions>().Enabled
            ? new HttpLifecycleGatewayClient(sp.GetRequiredService<HttpClient>(), sp.GetRequiredService<GatewayOptions>())
            : new DisabledLifecycleGatewayClient());

        return builder;
    }
}
