using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace ForgeFleet.Integrations;

/// <summary>
/// The one registration both hosts use. The Control Plane calls it to reach the broker as a library, and the
/// one-shot CLI calls it so its <c>issue</c> command resolves the same <see cref="GitHubTokenBroker"/> rather
/// than a parallel path. There is deliberately no second composition of the mint sequence. SPEC §18.1,
/// ADR-0039.
/// </summary>
public static class GitHubIntegrationServices
{
    /// <summary>
    /// Binds <see cref="GitHubIntegrationOptions"/>, validates it at startup, and registers the guard, the
    /// token service, the two HTTP clients, and the broker. Validation fails host construction, so a host
    /// configured to mint without a usable coordinate never answers a claim with a failure it could have
    /// refused to start with. SPEC §19.
    /// </summary>
    public static IServiceCollection AddGitHubIntegration(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        // Bind and validate at startup. The validator is a separate type so a failure names every missing
        // coordinate, and ValidateOnStart makes the refusal happen during host construction rather than on the first
        // claim — the SPEC §19 rule the LLM Gateway already follows.
        services
            .AddOptions<GitHubIntegrationOptions>()
            .Bind(configuration.GetSection(GitHubIntegrationOptions.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<GitHubIntegrationOptions>, GitHubIntegrationOptionsValidator>();

        services.AddSingleton(sp =>
        {
            var options = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<GitHubIntegrationOptions>>().Value;
            return options.App;
        });

        services.AddSingleton(sp =>
        {
            var options = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<GitHubIntegrationOptions>>().Value;
            var configuration = sp.GetRequiredService<IConfiguration>();

            // The guard knows the roots an agent can read: this checkout, the deployment's workspace root,
            // and whatever the host declared. Anything under them is refused even if it is a valid 0600 PEM.
            var forbidden = options.ForbiddenKeyRoots
                .Append(Directory.GetCurrentDirectory())
                .Append(configuration["Integrations:WorkspaceRoot"] ?? string.Empty);

            return new PrivateKeyGuard([.. forbidden]);
        });

        // A host that already owns a clock keeps it; two clocks would make a token's expiry disagree with the
        // lease's. The CLI has none, so it takes the system one.
        services.TryAddSingleton(TimeProvider.System);
        services.AddHttpClient<IGitHubInstallationTokenClient, GitHubInstallationTokenClient>();
        services.AddHttpClient<IGitHubTokenRevoker, GitHubTokenRevokeClient>();
        services.AddSingleton<GitHubAppTokenService>();
        services.AddSingleton<IGitHubTokenBroker, GitHubTokenBroker>();

        return services;
    }
}
