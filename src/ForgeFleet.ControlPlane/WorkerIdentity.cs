using System.Security.Claims;

namespace ForgeFleet.ControlPlane;

/// <summary>
/// The worker identity check the delivery endpoints share: the caller must be authenticated and must
/// be the worker it names in the path. A mismatch is <c>403</c> rather than a silent substitution,
/// because acting under another worker's name would put the fence on the wrong party. SPEC §9.1,
/// §11.3, ADR-0003.
/// </summary>
public static class WorkerIdentity
{
    /// <returns>The refusal to return, or <see langword="null"/> when the caller is the named worker.</returns>
    public static IResult? Authorize(ClaimsPrincipal user, string workerId)
    {
        if (OperatorIdentity.ActorIdOf(user) is not { } caller)
        {
            return Results.Problem(
                title: "Authentication required",
                detail: "Command delivery needs an authenticated worker identity. Authentication is not configured yet (ADR-0003).",
                statusCode: StatusCodes.Status401Unauthorized);
        }

        if (!string.Equals(caller, workerId, StringComparison.Ordinal))
        {
            return Results.Problem(
                title: "Worker identity mismatch",
                detail: "A worker may only read and report on commands for leases it holds under its own identity.",
                statusCode: StatusCodes.Status403Forbidden);
        }

        return null;
    }
}
