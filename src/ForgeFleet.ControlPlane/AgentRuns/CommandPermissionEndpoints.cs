using System.Diagnostics;
using System.Security.Claims;
using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.ControlPlane.Authorization;
using ForgeFleet.ControlPlane.Observability;
using ForgeFleet.ControlPlane.Projects;

namespace ForgeFleet.ControlPlane.AgentRuns;

/// <summary>
/// The precondition read from SPEC §16.10: which commands a surface may offer on a run right now, and
/// which need confirmation. It answers from the same predicates the submit path uses, so a console never
/// has to duplicate the state machine — and never has to submit a command to learn it would be refused.
/// </summary>
/// <remarks>
/// The read is not itself a capability decision: it reports what the caller's token could do, including
/// the capability a refused command is missing, rather than being gated by one. A surface that cannot
/// read this would have to guess, which is the failure the endpoint exists to remove. SPEC §9.1, §16.10.
/// </remarks>
public static class CommandPermissionEndpoints
{
    public static IEndpointRouteBuilder MapCommandPermissionEndpoints(this IEndpointRouteBuilder endpoints)
    {
        // A literal segment after the run parameter, so it is one route with `{runId}` rather than a
        // literal that would shadow a run id. The run is resolved in the caller's project, exactly as
        // inspection is, so another project's run is 404 here too. SPEC §12.3, ADR-0030.
        endpoints.MapGet("/v1/agent-runs/{runId}/command-permissions", ReadAsync);
        return endpoints;
    }

    private static async Task<IResult> ReadAsync(
        long runId,
        ClaimsPrincipal user,
        IAgentRunStore store,
        IProjectStore projects,
        ICommandCapabilityPolicy policy,
        CancellationToken cancellationToken)
    {
        // An anonymous caller learns nothing about runs, matching inspection. SPEC §9.1, ADR-0003.
        if (OperatorIdentity.ActorIdOf(user) is null)
        {
            return Results.Problem(
                title: "Authentication required",
                detail: "Reading command permissions needs an authenticated operator identity. Authentication is not configured yet (ADR-0003).",
                statusCode: StatusCodes.Status401Unauthorized);
        }

        var resolution = await ProjectIdentity.ResolveAsync(user, projects, cancellationToken);
        if (resolution is not ProjectResolution.Resolved project)
        {
            return resolution switch
            {
                ProjectResolution.Refused refused => refused.Refusal,
                _ => throw new InvalidOperationException($"Unhandled project resolution {resolution.GetType().Name}."),
            };
        }

        var run = await store.FindAsync(runId, project.ProjectId, cancellationToken);
        if (run is null)
        {
            return Results.Problem(
                title: "Run not found",
                detail: $"No agent run '{runId}' is visible to this caller.",
                statusCode: StatusCodes.Status404NotFound);
        }

        ObservabilityActivity.Annotate(Activity.Current, run);
        var permissions = CommandPermissionProjection.Project(
            run.State,
            policy.RequiredCapability,
            capability => OperatorIdentity.HasCapability(user, capability));

        return Results.Ok(new CommandPermissionsResponse(
            run.RunId,
            run.State,
            [.. permissions.Select(CommandPermissionResponse.FromDomain)],
            DeliveryModesResponse.Unknown));
    }
}
