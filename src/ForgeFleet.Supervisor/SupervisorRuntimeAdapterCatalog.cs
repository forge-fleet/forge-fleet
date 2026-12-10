using ForgeFleet.Contracts.Runtime;
using Microsoft.Extensions.DependencyInjection;

namespace ForgeFleet.Supervisor;

/// <summary>
/// The one registration point for config-selected runtime adapters. Adding an engine adds its
/// <c>IAgentRuntime</c> implementation and one descriptor here; the host composition does not gain
/// another branch. <see cref="SupervisorRuntimeOptions.Bind"/> normalizes names through this catalog,
/// so the accepted names and the registered implementations cannot drift. SPEC §16.7.
/// </summary>
public static class SupervisorRuntimeAdapterCatalog
{
    private sealed record Registration(string Name, Type ImplementationType, string[] Aliases);

    private static readonly Registration[] Registrations =
    [
        new(SupervisorRuntimeOptions.FakeAdapter, typeof(FakeAgentRuntime), []),
        new(SupervisorRuntimeOptions.PiAdapter, typeof(PiRpcAgentRuntime), ["PiRpc"]),
    ];

    /// <summary>The canonical names accepted by <c>Supervisor:Runtime:Adapter</c>, in registration order.</summary>
    public static IReadOnlyList<string> Names() =>
        [.. Registrations.Select(registration => registration.Name)];

    /// <summary>
    /// Resolves a configured name or alias to its canonical name. A missing value is
    /// <see cref="SupervisorRuntimeOptions.FakeAdapter"/>; an unknown value is refused with the full list, never
    /// replaced by the fake.
    /// </summary>
    public static string Normalize(string? adapter)
    {
        if (string.IsNullOrWhiteSpace(adapter))
        {
            return SupervisorRuntimeOptions.FakeAdapter;
        }

        var candidate = adapter.Trim();
        var registration = Registrations.FirstOrDefault(candidateRegistration => Matches(candidateRegistration, candidate))
            ?? throw new InvalidOperationException(
                $"Unknown Supervisor:Runtime:Adapter '{adapter}'. Use one of {string.Join(", ", Names().Select(name => $"'{name}'"))}.");
        return registration.Name;
    }

    /// <summary>
    /// The implementation registered as <c>IAgentRuntime</c> for a configured name. A name that
    /// <see cref="Normalize"/> accepted but that has no descriptor is a catalog defect, and is refused rather than
    /// silently mapped to the fake.
    /// </summary>
    public static Type ImplementationTypeFor(string adapter)
    {
        var normalized = Normalize(adapter);
        var registration = Registrations.FirstOrDefault(
                candidateRegistration => string.Equals(candidateRegistration.Name, normalized, StringComparison.Ordinal))
            ?? throw new InvalidOperationException(
                $"Supervisor:Runtime:Adapter '{adapter}' has no registered implementation. Fix the adapter catalog.");
        return registration.ImplementationType;
    }

    /// <summary>
    /// Registers the selected implementation as the host's <c>IAgentRuntime</c>. Composition calls this instead of
    /// branching on adapter names, so a new registration is the only edit the host needs.
    /// </summary>
    public static void Register(IServiceCollection services, string adapter)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddSingleton(typeof(IAgentRuntime), ImplementationTypeFor(adapter));
    }

    private static bool Matches(Registration registration, string candidate)
    {
        if (string.Equals(candidate, registration.Name, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return Array.Exists(
            registration.Aliases,
            alias => string.Equals(candidate, alias, StringComparison.OrdinalIgnoreCase));
    }
}
