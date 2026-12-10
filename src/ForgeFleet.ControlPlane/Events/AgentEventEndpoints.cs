using System.Security.Claims;
using ForgeFleet.ControlPlane.Projects;
using Microsoft.AspNetCore.Mvc;

namespace ForgeFleet.ControlPlane.Events;

/// <summary>
/// The history half of <c>GET /v1/agent-runs/{id}/events</c> from SPEC §12.3. The spec offers "history
/// or SSE with cursor"; this is the history, paged by a per-run sequence cursor. Streaming is
/// deliberately out of scope, so this delivers ordering correctly rather than a partial stream
/// (ADR-0023).
/// </summary>
public static class AgentEventEndpoints
{
    /// <summary>The most events one page may return when the caller asks for a full page.</summary>
    public static readonly int MaxPageSize = 200;

    /// <summary>The page size a caller gets when it does not ask for one.</summary>
    public static readonly int DefaultPageSize = 50;

    public static IEndpointRouteBuilder MapAgentRunEventEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/v1/agent-runs/{runId}/events", ReadAsync);
        return endpoints;
    }

    private static async Task<IResult> ReadAsync(
        long runId,
        [FromQuery] long? after,
        [FromQuery] int? max,
        ClaimsPrincipal user,
        IAgentEventStore store,
        IProjectStore projects,
        CancellationToken cancellationToken)
    {
        // The same authorization as the rest of the run API: an anonymous caller is refused, not
        // handed an empty list that would hide the run. SPEC §9.1, §12.3, ADR-0003.
        if (OperatorIdentity.ActorIdOf(user) is null)
        {
            return Results.Problem(
                title: "Authentication required",
                detail: "Reading a run's event history needs an authenticated operator identity. Authentication is not configured yet (ADR-0003).",
                statusCode: StatusCodes.Status401Unauthorized);
        }

        // A negative cursor is a caller bug rather than "start at the beginning": accepting it would
        // make an off-by-one look like a valid request. SPEC §16.3.
        if (after is < 0)
        {
            return Invalid("'after' must be zero or a sequence already returned; omit it to start at the beginning.");
        }

        if (max is <= 0)
        {
            return Invalid("'max' must be positive when supplied.");
        }

        // A caller whose token names no project it owns has nothing to read. SPEC §9.1, ADR-0030.
        var resolution = await ProjectIdentity.ResolveAsync(user, projects, cancellationToken);
        if (resolution is not ProjectResolution.Resolved project)
        {
            return resolution switch
            {
                ProjectResolution.Refused refused => refused.Refusal,
                _ => throw new InvalidOperationException($"Unhandled project resolution {resolution.GetType().Name}."),
            };
        }

        var page = await store.ReadAsync(
            runId,
            project.ProjectId,
            after ?? 0,
            Math.Clamp(max ?? DefaultPageSize, 1, MaxPageSize),
            cancellationToken);

        if (page is null)
        {
            // §12.3 lists 404 for "run not accessible": another project's run is a miss, not a 403.
            return Results.Problem(
                title: "Run not found",
                detail: $"No agent run '{runId}' exists.",
                statusCode: StatusCodes.Status404NotFound);
        }

        return Results.Ok(new AgentEventPageResponse(
            runId,
            page.NextSequence,
            page.HasMore,
            page.HistoryExpired,
            [.. page.Events.Select(AgentEventResponse.FromDomain)]));
    }

    private static IResult Invalid(string detail) =>
        Results.Problem(title: "Invalid event query", detail: detail, statusCode: StatusCodes.Status400BadRequest);
}
