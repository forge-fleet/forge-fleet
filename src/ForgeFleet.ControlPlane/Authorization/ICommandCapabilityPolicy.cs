using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.ControlPlane.Authorization;

/// <summary>
/// Resolves the capability a command type needs. The seam exists so a test can prove an unmapped type
/// is refused, rather than only proving the types that happen to be mapped today. SPEC §9.1, ADR-0031.
/// </summary>
public interface ICommandCapabilityPolicy
{
    /// <returns>The capability name, or <see langword="null"/> when the type has no policy.</returns>
    string? RequiredCapability(AgentCommandType type);
}
