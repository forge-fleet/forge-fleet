using System.Security.Claims;
using ForgeFleet.Contracts.Tasks;
using ForgeFleet.ControlPlane.Projects;
using Microsoft.AspNetCore.Mvc;
using WorkTask = ForgeFleet.Contracts.Tasks.Task;
namespace ForgeFleet.ControlPlane.Tasks;

/// <summary>
/// The collection read of <c>GET /v1/projects/{projectId}/tasks</c>: a project's tasks, newest first,
/// paged by a task-id cursor. Each row is a <see cref="TaskSummary"/>, not a whole task: a page of full
/// instructions would be megabytes for text an operator reads one task at a time (ADR-0032). The path names the project so the read is naturally scoped; a path project
/// other than the token's is <c>404</c>. SPEC §12.3, ADR-0032.
/// </summary>
public static class TaskListEndpoints
{
    /// <summary>The most tasks one page may return when the caller asks for a full page.</summary>
    public static readonly int MaxPageSize = 200;

    /// <summary>The page size a caller gets when it does not ask for one.</summary>
    public static readonly int DefaultPageSize = 50;

    public static IEndpointRouteBuilder MapTaskListEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/v1/projects/{projectId}/tasks", ListAsync);
        return endpoints;
    }

    /// <summary>
    /// Suppresses S107 ("too many parameters"). Each query value is its own binding contract and is
    /// validated in place, so collapsing them into one record would hide which value is the cursor.
    /// </summary>
    [SuppressMessage(
        "Major Code Smell",
        "S107:Methods should not have too many parameters",
        Justification = "A minimal-API handler's parameters are its binding contract; each is bound from the route or query and validated in place.")]
    private static async Task<IResult> ListAsync(
        long projectId,
        [FromQuery] long? after,
        [FromQuery] int? max,
        ClaimsPrincipal user,
        ITaskStore store,
        IProjectStore projects,
        CancellationToken cancellationToken)
    {
        // An anonymous caller is refused rather than handed an empty list that would hide whether any
        // task exists. SPEC §9.1, §12.3, ADR-0003.
        if (OperatorIdentity.ActorIdOf(user) is null)
        {
            return Results.Problem(
                title: "Authentication required",
                detail: "Listing tasks needs an authenticated operator identity.",
                statusCode: StatusCodes.Status401Unauthorized);
        }

        if (after is <= 0)
        {
            return Invalid("'after' must be a positive task id already returned; omit it to start at the newest task.");
        }

        if (max is <= 0)
        {
            return Invalid("'max' must be positive when supplied.");
        }

        // A caller whose token names no project it owns has nothing to list; it is refused rather than
        // shown an empty page. SPEC §9.1, ADR-0030.
        var resolution = await ProjectIdentity.ResolveAsync(user, projects, cancellationToken);
        if (resolution is not ProjectResolution.Resolved project)
        {
            return resolution switch
            {
                ProjectResolution.Refused refused => refused.Refusal,
                _ => throw new InvalidOperationException($"Unhandled project resolution {resolution.GetType().Name}."),
            };
        }

        if (project.ProjectId != projectId)
        {
            // A path project other than the token's is 404, the same answer an unknown project earns, so
            // the route cannot probe which projects exist. SPEC §12.3, ADR-0030.
            return Results.Problem(
                title: "Project not found",
                detail: $"No project '{projectId}' exists for this caller.",
                statusCode: StatusCodes.Status404NotFound);
        }

        var page = await store.ListAsync(
            new TaskListQuery(
                project.ProjectId,
                after,
                Math.Clamp(max ?? DefaultPageSize, 1, MaxPageSize)),
            cancellationToken);

        var response = new TaskPageResponse(
            page.NextTaskId,
            page.HasMore,
            [.. page.Tasks.Select(TaskSummary.FromDomain)]);

        return Results.Ok(response);
    }

    private static IResult Invalid(string detail) =>
        Results.Problem(title: "Invalid task query", detail: detail, statusCode: StatusCodes.Status400BadRequest);
}
