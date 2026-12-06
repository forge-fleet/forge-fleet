using System.Globalization;
using System.Security.Claims;

namespace ForgeFleet.ControlPlane.Projects;

/// <summary>
/// The one place the acting project is derived. A token names the project it may act in through a
/// single <c>project</c> claim; the claim is a request, and the caller's membership is proved against
/// the stored owner before anything is written or read. A missing, ambiguous, or foreign claim is
/// refused <c>403</c> rather than defaulted, because a fallback would file one tenant's run under
/// another tenant's visibility. SPEC §9.1, §12.3, ADR-0030.
/// </summary>
public static class ProjectIdentity
{
    /// <summary>The claim type carrying the project a token may act in. ADR-0030.</summary>
    public const string ClaimType = "project";

    /// <summary>
    /// Resolves the project for a caller that needs to act in one.
    /// </summary>
    /// <returns>
    /// The project id and the refusal to return when there is none; exactly one of the two is set.
    /// </returns>
    public static async Task<ProjectResolution> ResolveAsync(
        ClaimsPrincipal user,
        IProjectStore projects,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(projects);

        if (OperatorIdentity.ActorIdOf(user) is not { } actorId)
        {
            return new ProjectResolution.Refused(Results.Problem(
                title: "Authentication required",
                detail: "Acting in a project needs an authenticated operator identity. Authentication is not configured yet (ADR-0003).",
                statusCode: StatusCodes.Status401Unauthorized));
        }

        var claimCount = ClaimCount(user);
        if (claimCount == 0 || !TryParseClaim(user, out var projectId))
        {
            return new ProjectResolution.Refused(Forbidden(
                claimCount switch
                {
                    0 => "The token names no project, so the run cannot be bound. Issue a token with a 'project' claim for a project you own (ADR-0030).",
                    > 1 => "The token names more than one project, so the run cannot be bound to one. Issue a token with exactly one 'project' claim (ADR-0030).",
                    // A claim is a string; the project id is an integer, so a non-numeric claim is simply not a
                    // project this caller owns. It answers the same 403 as an unknown id rather than a framework
                    // 400, so a malformed token reveals nothing about which shape would have worked. SPEC §9.1.
                    _ => "The token's 'project' claim is not a project this caller owns. SPEC §9.1, §12.3.",
                }));
        }

        // The claim is proved before it is used: an actor can only act in a project it owns.
        var project = await projects.FindOwnedAsync(projectId, actorId, cancellationToken);
        return project is null
            ? new ProjectResolution.Refused(Forbidden(
                $"The token's project '{projectId}' does not exist or is not owned by this caller. SPEC §9.1, §12.3."))
            : new ProjectResolution.Resolved(project.ProjectId);
    }

    /// <summary>
    /// The single project id a token names, proved to be well-formed but not proved to be owned. Shared with
    /// the audit writer, which records a refusal under the caller's project only when this resolves, so a
    /// change to how a <c>project</c> claim is read reaches both callers. ADR-0030.
    /// </summary>
    /// <returns>
    /// <see langword="false"/> when the token names no project, more than one, or a value that is not a
    /// project id — the three cases <see cref="ResolveAsync"/> turns into a <c>403</c>.
    /// </returns>
    public static bool TryParseClaim(ClaimsPrincipal user, out long projectId)
    {
        ArgumentNullException.ThrowIfNull(user);

        projectId = 0;
        return ClaimCount(user) == 1
            && long.TryParse(
                user.FindAll(ClaimType).Select(c => c.Value).First().Trim(),
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out projectId);
    }

    /// <summary>
    /// How many distinct project claims the token carries. More than one is ambiguous rather than "any of
    /// them": the run would be filed under whichever the server happened to pick. A person acting in two
    /// projects needs two tokens until a membership model exists (ADR-0030).
    /// </summary>
    private static int ClaimCount(ClaimsPrincipal user) =>
        user.FindAll(ClaimType).Select(c => c.Value).Distinct(StringComparer.Ordinal).Count();

    private static IResult Forbidden(string detail) =>
        Results.Problem(
            title: "Project required",
            detail: detail,
            statusCode: StatusCodes.Status403Forbidden);
}
