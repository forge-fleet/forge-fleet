using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// A policy that maps no command type, modelling a contract type added without an entry. The
/// middleware must refuse it <c>403</c> rather than let it through, so a missing mapping cannot become
/// an anonymous path. SPEC §9.1, ADR-0031.
/// </summary>
public sealed class UnmappedCommandCapabilityPolicy : Authorization.ICommandCapabilityPolicy
{
    public string? RequiredCapability(AgentCommandType type) => null;
}
