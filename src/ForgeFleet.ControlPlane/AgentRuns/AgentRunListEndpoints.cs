using System.Globalization;
using System.Security.Claims;
using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.ControlPlane.Projects;
using Microsoft.AspNetCore.Mvc;

namespace ForgeFleet.ControlPlane.AgentRuns;

/// <summary>
/// The collection read of <c>GET /v1/agent-runs</c> from SPEC §12.3: a project's runs with optional
/// filters, paged by a run-id cursor. The path is the bare collection, so it cannot be shadowed by the
/// existing <c>{runId}</c> route — a literal segment and a parameter at the same position would be a
/// routing accident, not a design. SPEC §12.3, ADR-0032.
/// </summary>
public static class AgentRunListEndpoints
{
    /// <summary>The most runs one page may return when the caller asks for a full page.</summary>
    public static readonly int MaxPageSize = 200;

    /// <summary>The page size a caller gets when it does not ask for one.</summary>
    public static readonly int DefaultPageSize = 50;

    public static IEndpointRouteBuilder MapAgentRunListEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/v1/agent-runs", ListAsync);
        return endpoints;
    }

    /// <summary>
    /// Suppresses S107 ("too many parameters"). Each query value is its own binding contract and is
    /// validated in place, so collapsing them into one record would hide which value is a filter and
    /// which is the cursor. SPEC §12.3.
    /// </summary>
    [SuppressMessage(
        "Major Code Smell",
        "S107:Methods should not have too many parameters",
        Justification = "A minimal-API handler's parameters are its binding contract; each is bound from the query and validated in place.")]
    private static async Task<IResult> ListAsync(
        [FromQuery] string? state,
        [FromQuery] string? taskId,
        [FromQuery] string? attemptId,
        [FromQuery] string? agentId,
        [FromQuery] DateTimeOffset? createdAfter,
        [FromQuery] long? after,
        [FromQuery] int? max,
        ClaimsPrincipal user,
        IAgentRunStore store,
        IProjectStore projects,
        CancellationToken cancellationToken)
    {
        // The same authorization as the rest of the run API: an anonymous caller is refused rather than
        // handed an empty list that would hide whether any run exists. SPEC §9.1, §12.3, ADR-0003.
        if (OperatorIdentity.ActorIdOf(user) is null)
        {
            return Results.Problem(
                title: "Authentication required",
                detail: "Listing runs needs an authenticated operator identity. Authentication is not configured yet (ADR-0003).",
                statusCode: StatusCodes.Status401Unauthorized);
        }

        // A negative cursor is a caller bug rather than "start at the beginning": accepting it would
        // make an off-by-one look like a valid request. SPEC §16.3.
        if (after is <= 0)
        {
            return Invalid("'after' must be a positive run id already returned; omit it to start at the newest run.");
        }

        if (max is <= 0)
        {
            return Invalid("'max' must be positive when supplied.");
        }

        // An unknown state is refused rather than silently ignored, so a filter a client believes it
        // applied never returns the whole project. SPEC §16.3.
        // Matched against the names rather than parsed: Enum.TryParse also accepts a numeric string, so
        // "3" would silently mean a state the caller never named. SPEC §16.3.
        AgentRunState? parsedState = null;
        if (state is not null)
        {
            var name = Enum.GetNames<AgentRunState>()
                .FirstOrDefault(n => string.Equals(n, state.Trim(), StringComparison.OrdinalIgnoreCase));

            if (name is null)
            {
                return Invalid(
                    $"'state' must be one of {string.Join(", ", Enum.GetNames<AgentRunState>())}.");
            }

            parsedState = Enum.Parse<AgentRunState>(name);
        }

        // The task id is a minted key, so a value that is not a positive integer cannot match any run.
        // Refusing it is clearer than an empty page that looks like "no runs for that task". SPEC §10.
        long? parsedTaskId = null;
        if (taskId is not null)
        {
            if (!long.TryParse(taskId, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
                || parsed <= 0)
            {
                return Invalid("'taskId' must be a positive task id when supplied.");
            }

            parsedTaskId = parsed;
        }

        // The identifier filters are bounded text columns and are validated like a create body, so a
        // value the database cannot compare is a 400 rather than an unhandled 500. SPEC §16.3.
        foreach (var (name, value) in new[]
        {
            (nameof(attemptId), attemptId),
            (nameof(agentId), agentId),
        })
        {
            if (value is not null && IdentifierRules.Check(value) is { } problem)
            {
                return Invalid($"'{name}' is not an accepted identifier ({problem}).");
            }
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

        var query = new AgentRunListQuery(
            project.ProjectId,
            parsedState,
            parsedTaskId,
            attemptId?.Trim(),
            agentId?.Trim(),
            createdAfter,
            after,
            Math.Clamp(max ?? DefaultPageSize, 1, MaxPageSize));

        var page = await store.ListAsync(query, cancellationToken);

        return Results.Ok(new AgentRunPageResponse(page.NextRunId, page.HasMore, page.Runs));
    }

    private static IResult Invalid(string detail) =>
        Results.Problem(title: "Invalid run query", detail: detail, statusCode: StatusCodes.Status400BadRequest);
}
