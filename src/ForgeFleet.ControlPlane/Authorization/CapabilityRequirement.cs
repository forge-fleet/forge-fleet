using Microsoft.AspNetCore.Authorization;

namespace ForgeFleet.ControlPlane.Authorization;

/// <summary>
/// One capability a caller must hold. A requirement rather than an endpoint-local check, so the
/// decision is made by the authorization pipeline and a new endpoint opts into the same rule instead
/// of copying it. SPEC §9.1, ADR-0031.
/// </summary>
public sealed class CapabilityRequirement(string capability) : IAuthorizationRequirement
{
    public string Capability { get; } = capability;
}
