using System.Globalization;
using System.Security.Claims;
using ForgeFleet.ControlPlane.Projects;
using Microsoft.AspNetCore.Mvc;

namespace ForgeFleet.ControlPlane.Audit;

/// <summary>
/// The read of <c>GET /v1/audit-events</c> from SPEC §12.3: the caller's project's authorization decisions,
/// newest first, cursor-paged. The path is a literal collection segment, so it does not shadow any
/// <c>{runId}</c> route. A row names the target's identity and nothing else — no task, agent, or payload —
/// because a refusal can be aimed at a run the caller may not read. SPEC §10, §12.3, LC-08.
/// </summary>
public static class AuditEventEndpoints
{
    /// <summary>The most rows one page may return when the caller asks for a full page.</summary>
    public static readonly int MaxPageSize = 200;

    /// <summary>The page size a caller gets when it does not ask for one.</summary>
    public static readonly int DefaultPageSize = 50;

    public static IEndpointRouteBuilder MapAuditEventEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/v1/audit-events", ListAsync);
        return endpoints;
    }

    private static async Task<IResult> ListAsync(
        [FromQuery] long? after,
        [FromQuery] int? max,
        ClaimsPrincipal user,
        IAuditStore store,
        IProjectStore projects,
        CancellationToken cancellationToken)
    {
        // The same authorization as the rest of the operator API: an anonymous caller is refused rather
        // than handed an empty trail that would hide whether anything was recorded. SPEC §9.1, ADR-0003.
        if (OperatorIdentity.ActorIdOf(user) is null)
        {
            return Results.Problem(
                title: "Authentication required",
                detail: "Reading the audit trail needs an authenticated operator identity. Authentication is not configured yet (ADR-0003).",
                statusCode: StatusCodes.Status401Unauthorized);
        }

        // A non-positive cursor is a caller bug rather than "start at the newest row": accepting it would
        // make an off-by-one look like a valid request. SPEC §16.3.
        if (after is <= 0)
        {
            return Invalid("'after' must be a positive audit id already returned; omit it to start at the newest decision.");
        }

        if (max is <= 0)
        {
            return Invalid("'max' must be positive when supplied.");
        }

        // The trail is one project's: a caller whose token names no project it owns has nothing to read.
        // SPEC §9.1, ADR-0030.
        var resolution = await ProjectIdentity.ResolveAsync(user, projects, cancellationToken);
        if (resolution is not ProjectResolution.Resolved project)
        {
            return resolution switch
            {
                ProjectResolution.Refused refused => refused.Refusal,
                _ => throw new InvalidOperationException($"Unhandled project resolution {resolution.GetType().Name}."),
            };
        }

        var page = await store.ListAsync(
            new AuditEventListQuery(
                project.ProjectId,
                after,
                Math.Clamp(max ?? DefaultPageSize, 1, MaxPageSize)),
            cancellationToken);

        return Results.Ok(new AuditEventPageResponse(
            page.NextAuditEventId,
            page.HasMore,
            [.. page.Events.Select(AuditEventResponse.FromDomain)]));
    }

    private static IResult Invalid(string detail) =>
        Results.Problem(title: "Invalid audit query", detail: detail, statusCode: StatusCodes.Status400BadRequest);
}
