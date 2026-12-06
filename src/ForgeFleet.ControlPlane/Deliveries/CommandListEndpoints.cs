using System.Security.Claims;
using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.ControlPlane.Projects;
using Microsoft.AspNetCore.Mvc;

namespace ForgeFleet.ControlPlane.Deliveries;

/// <summary>
/// The collection read of <c>GET /v1/agent-runs/{runId}/commands</c> from SPEC §12.3: the commands
/// submitted against one run with their current delivery status, filtered and paged by the run's own
/// command sequence. The path adds a literal segment after the run parameter rather than a second
/// <c>{runId}</c>-shaped route, so it cannot shadow the single-command read. SPEC §12.3, ADR-0032,
/// ADR-0036.
/// </summary>
public static class CommandListEndpoints
{
    /// <summary>The most commands one page may return when the caller asks for a full page.</summary>
    public static readonly int MaxPageSize = 200;

    /// <summary>The page size a caller gets when it does not ask for one.</summary>
    public static readonly int DefaultPageSize = 50;

    public static IEndpointRouteBuilder MapCommandListEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/v1/agent-runs/{runId}/commands", ListAsync);
        return endpoints;
    }

    private static async Task<IResult> ListAsync(
        long runId,
        [FromQuery] string? status,
        [FromQuery] long? after,
        [FromQuery] int? max,
        ClaimsPrincipal user,
        ICommandDeliveryStore store,
        IProjectStore projects,
        CancellationToken cancellationToken)
    {
        // The same authorization as the rest of the operator surface: an anonymous caller is refused
        // rather than handed an empty list that would hide whether commands exist. SPEC §9.1, ADR-0003.
        if (OperatorIdentity.ActorIdOf(user) is null)
        {
            return Results.Problem(
                title: "Authentication required",
                detail: "Listing a run's commands needs an authenticated operator identity. Authentication is not configured yet (ADR-0003).",
                statusCode: StatusCodes.Status401Unauthorized);
        }

        // A negative cursor is a caller bug rather than "start at the beginning": accepting it would make
        // an off-by-one look like a valid request. SPEC §16.3.
        if (after is < 0)
        {
            return Invalid("'after' must be zero or a sequence already returned; omit it to start at the first command.");
        }

        if (max is <= 0)
        {
            return Invalid("'max' must be positive when supplied.");
        }

        // An unknown status is refused rather than silently ignored, so a filter a client believes it
        // applied never returns every command. Matched against the names rather than parsed: Enum.TryParse
        // also accepts a numeric string, so "3" would silently mean a status the caller never named.
        // SPEC §16.3.
        CommandDeliveryStatus? parsedStatus = null;
        if (status is not null)
        {
            var name = Enum.GetNames<CommandDeliveryStatus>()
                .FirstOrDefault(n => string.Equals(n, status.Trim(), StringComparison.OrdinalIgnoreCase));

            if (name is null)
            {
                return Invalid(
                    $"'status' must be one of {string.Join(", ", Enum.GetNames<CommandDeliveryStatus>())}.");
            }

            parsedStatus = Enum.Parse<CommandDeliveryStatus>(name);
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

        var page = await store.ListAsync(
            new CommandListQuery(
                runId,
                project.ProjectId,
                parsedStatus,
                after ?? 0,
                Math.Clamp(max ?? DefaultPageSize, 1, MaxPageSize)),
            cancellationToken);

        if (page is null)
        {
            // §12.3 lists 404 for "run not accessible": another project's run is a miss, not a 403.
            return Results.Problem(
                title: "Run not found",
                detail: $"No agent run '{runId}' exists.",
                statusCode: StatusCodes.Status404NotFound);
        }

        return Results.Ok(new CommandListPageResponse(
            runId,
            page.NextSequence,
            page.HasMore,
            [.. page.Commands.Select(CommandSummaryResponse.FromSummary)]));
    }

    private static IResult Invalid(string detail) =>
        Results.Problem(title: "Invalid command query", detail: detail, statusCode: StatusCodes.Status400BadRequest);
}
