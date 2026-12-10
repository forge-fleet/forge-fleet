using ForgeFleet.ControlPlane.Authorization;

namespace ForgeFleet.ControlPlane.Auth;

/// <summary>
/// The one rule for "this user can be created or bootstrapped": every field a minted token needs is present and every
/// capability is one this build enforces. The startup validation of the bootstrap user and the <c>users</c> command
/// both call it, so a command cannot write a row the host would refuse to start on. ADR-0003, ADR-0047.
/// </summary>
public static class UserRules
{
    /// <summary>The capabilities the console gives a new operator by default: every command authority and task intake.</summary>
    public static IReadOnlyList<string> DefaultCapabilities { get; } =
        [ControlPlaneCapabilities.Steer, ControlPlaneCapabilities.Checkpoint, ControlPlaneCapabilities.Budget,
         ControlPlaneCapabilities.Finalize, ControlPlaneCapabilities.Kill, ControlPlaneCapabilities.Tasks];

    /// <summary>The reason these claims cannot be a user, or <see langword="null"/> when they can.</summary>
    public static string? ProblemWith(
        string? username,
        string? password,
        string? actorId,
        long projectId,
        IReadOnlyList<string>? capabilities)
    {
        if (string.IsNullOrWhiteSpace(username))
        {
            return "a username is required.";
        }

        if (string.IsNullOrEmpty(password))
        {
            return "a password is required.";
        }

        if (string.IsNullOrWhiteSpace(actorId))
        {
            return "an actor id is required.";
        }

        if (projectId <= 0)
        {
            return "the project id must be positive.";
        }

        var unknown = (capabilities ?? [])
            .Where(capability => !ControlPlaneCapabilities.All.Contains(capability, StringComparer.Ordinal))
            .ToList();
        if (unknown.Count > 0)
        {
            return $"unknown capability {string.Join(", ", unknown)}; known capabilities are "
                + $"{string.Join(", ", ControlPlaneCapabilities.All)}.";
        }

        return null;
    }
}
