using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace ForgeFleet.Shared;

/// <summary>
/// Loads <c>appsettings.local.json</c> in Development only, so a developer's provider key
/// stays out of the repository (the file is gitignored). In any other environment the
/// file is ignored entirely rather than silently taking effect. See docs/dev-setup.md.
/// </summary>
/// <remarks>
/// The local stack (<c>make dev-stack</c>) sets <see cref="StackMarkerVariable"/> so the file is not loaded:
/// the stack supplies each setting as an environment variable, and this file is added after the environment
/// provider. Loading both would let the file silently override the stack, which is the drift between a host
/// run and a stack run that ADR-0046 forbids. One source of truth per setting.
/// Linked into the hosting projects as shared source rather than shared as a package:
/// this file must never be reachable from the agent-facing assemblies.
/// </remarks>
public static class LocalSettingsFileExtensions
{
    public const string FileName = "appsettings.local.json";

    /// <summary>Set to <c>1</c> by the local stack, whose process environment is the only configuration source.</summary>
    public const string StackMarkerVariable = "FORGEFLEET_DEV_STACK";

    public static IConfigurationBuilder AddLocalSettingsFile(this IConfigurationBuilder builder)
    {
        var environmentName =
            Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT")
            ?? Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT")
            ?? Environments.Production;

        return ShouldLoad(environmentName, Environment.GetEnvironmentVariable(StackMarkerVariable))
            ? builder.AddJsonFile(FileName, optional: true, reloadOnChange: true)
            : builder;
    }

    /// <summary>
    /// The one rule both the host and its tests read: the file belongs to a Development host run outside the
    /// stack. It is never a configuration source in another environment, and never one inside the stack.
    /// </summary>
    public static bool ShouldLoad(string? environmentName, string? stackMarker) =>
        string.Equals(environmentName, Environments.Development, StringComparison.OrdinalIgnoreCase)
        && stackMarker is not "1";
}
