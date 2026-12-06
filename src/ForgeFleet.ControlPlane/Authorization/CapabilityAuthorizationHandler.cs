using Microsoft.AspNetCore.Authorization;

namespace ForgeFleet.ControlPlane.Authorization;

/// <summary>
/// Answers <see cref="CapabilityRequirement"/> from the validated token's <c>capabilities</c> or
/// <c>scope</c> claims. One handler because "may this caller do that" must not be derived
/// differently by two endpoints; <see cref="OperatorIdentity.HasCapability"/> is the claim reading it
/// shares. SPEC §9.1, ADR-0031.
/// </summary>
public sealed class CapabilityAuthorizationHandler : AuthorizationHandler<CapabilityRequirement>
{
    protected override Task HandleRequirementAsync(
        AuthorizationHandlerContext context,
        CapabilityRequirement requirement)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(requirement);

        if (OperatorIdentity.HasCapability(context.User, requirement.Capability))
        {
            context.Succeed(requirement);
        }

        return Task.CompletedTask;
    }
}
