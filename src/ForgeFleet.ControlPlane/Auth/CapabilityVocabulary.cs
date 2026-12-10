using ForgeFleet.ControlPlane.Authorization;

namespace ForgeFleet.ControlPlane.Auth;

/// <summary>
/// The one expansion of a declared capability list into the closed vocabulary of
/// <see cref="ControlPlaneCapabilities"/>, shared by the <c>users</c> and <c>token</c> commands so the two cannot accept
/// different sets. A name outside the vocabulary is refused rather than dropped: a dropped <c>kill</c> leaves the operator
/// believing a credential can act, and a dropped typo would fall back to a default set that grants more. SPEC §9.1,
/// ADR-0031, ADR-0047.
/// </summary>
public static class CapabilityVocabulary
{
    /// <summary>
    /// Expands repeated and comma/space-separated values, ordered by the vocabulary rather than by the command line so the
    /// same request mints the same claims twice. Returns <see langword="false"/> with a message when a name is unknown.
    /// </summary>
    public static bool TryExpand(IEnumerable<string> declared, out IReadOnlyList<string> capabilities, out string? error)
    {
        ArgumentNullException.ThrowIfNull(declared);

        var requested = declared
            .SelectMany(value => value.Split([',', ' '], StringSplitOptions.RemoveEmptyEntries))
            .ToList();

        var unknown = requested
            .Where(name => !ControlPlaneCapabilities.All.Contains(name, StringComparer.Ordinal))
            .ToList();
        if (unknown.Count > 0)
        {
            capabilities = [];
            error = $"Unknown capability {string.Join(", ", unknown)}. Known: {string.Join(", ", ControlPlaneCapabilities.All)}.";
            return false;
        }

        capabilities = ControlPlaneCapabilities.All.Where(name => requested.Contains(name, StringComparer.Ordinal)).ToList();
        error = null;
        return true;
    }
}
