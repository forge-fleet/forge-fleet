using System.Security.Claims;

namespace ForgeFleet.ControlPlane;

/// <summary>
/// The authenticated caller's identity, taken from the validated token rather than from anything a
/// client wrote in a request body. One implementation because "who is acting" must not be derived
/// differently by two endpoints. SPEC §9.1.
/// </summary>
public static class OperatorIdentity
{
    /// <summary>The caller's subject, or <see langword="null"/> when there is no identity.</summary>
    public static string? ActorIdOf(ClaimsPrincipal user) =>
        user.Identity is { IsAuthenticated: true }
            ? user.FindFirstValue(ClaimTypes.NameIdentifier) ?? user.FindFirstValue("sub") ?? user.Identity.Name
            : null;

    public static bool HasCapability(ClaimsPrincipal user, string capability)
    {
        if (user.FindAll("capabilities").Any(c => string.Equals(c.Value, capability, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return user.FindAll("scope").Any(c =>
            c.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Any(scope => string.Equals(scope, capability, StringComparison.OrdinalIgnoreCase)));
    }
}
