using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.ControlPlane.Authorization;

/// <summary>
/// The one mapping from a command type to the capability it needs. A type with no mapping returns
/// <see langword="null"/> so the caller refuses it: a command added to the contract without a policy
/// fails closed rather than inheriting the anonymous path. SPEC §9.1, §16.2, ADR-0031.
/// </summary>
public sealed class CommandCapabilityPolicy : ICommandCapabilityPolicy
{
    public string? RequiredCapability(AgentCommandType type) => type switch
    {
        // Ordinary operator work inside the caller's own project. SPEC §9.1.
        AgentCommandType.Steer or AgentCommandType.Pause or AgentCommandType.Resume
            or AgentCommandType.RequestStatus => ControlPlaneCapabilities.Steer,
        AgentCommandType.Checkpoint => ControlPlaneCapabilities.Checkpoint,
        AgentCommandType.ExtendBudget => ControlPlaneCapabilities.Budget,
        // A cancellation stops work for good, so it needs the same authority as finalization.
        AgentCommandType.Finalize or AgentCommandType.Cancel => ControlPlaneCapabilities.Finalize,
        AgentCommandType.Kill => ControlPlaneCapabilities.Kill,
        _ => null,
    };
}
