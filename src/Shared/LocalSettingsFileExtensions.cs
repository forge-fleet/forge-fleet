using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace ForgeFleet.Shared;

/// <summary>
/// Loads <c>appsettings.local.json</c> in Development only, so a developer's provider key
/// stays out of the repository (the file is gitignored). In any other environment the
/// file is ignored entirely rather than silently taking effect. See docs/dev-setup.md.
/// </summary>
/// <remarks>
/// Linked into the hosting projects as shared source rather than shared as a package:
/// this file must never be reachable from the agent-facing assemblies.
/// </remarks>
public static class LocalSettingsFileExtensions
{
    public const string FileName = "appsettings.local.json";

    public static IConfigurationBuilder AddLocalSettingsFile(this IConfigurationBuilder builder)
    {
        var environmentName =
            Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT")
            ?? Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT")
            ?? Environments.Production;

        return string.Equals(environmentName, Environments.Development, StringComparison.OrdinalIgnoreCase)
            ? builder.AddJsonFile(FileName, optional: true, reloadOnChange: true)
            : builder;
    }
}
