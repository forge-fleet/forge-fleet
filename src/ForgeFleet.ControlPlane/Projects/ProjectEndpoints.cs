using System.Security.Claims;
using ForgeFleet.ControlPlane.Persistence;

namespace ForgeFleet.ControlPlane.Projects;

/// <summary>
/// Project creation from [ADR-0030](../../../../docs/adr/0030-project-binding-and-scoped-run-reads.md).
/// A project exists so a run can be bound to one and its reads scoped by it; the owner is the
/// authenticated actor, and it is the membership model for this milestone. Listing, deletion, and
/// <c>RepositoryBinding</c> are deliberately absent. SPEC §10, §9.1.
/// </summary>
public static class ProjectEndpoints
{
    public static IEndpointRouteBuilder MapProjectEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/v1/projects", CreateAsync);
        return endpoints;
    }

    private static async Task<IResult> CreateAsync(
        CreateProjectRequest? request,
        ClaimsPrincipal user,
        IProjectStore store,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        // The owner comes from the authenticated identity, never from the body. SPEC §9.1, ADR-0003.
        if (OperatorIdentity.ActorIdOf(user) is not { } actorId)
        {
            return Results.Problem(
                title: "Authentication required",
                detail: "Creating a project needs an authenticated operator identity. Authentication is not configured yet (ADR-0003).",
                statusCode: StatusCodes.Status401Unauthorized);
        }

        if (request?.UnknownFields is { Count: > 0 } unknown)
        {
            // A client-supplied owner or id would be a claim the server never honours; refusing it is
            // clearer than silently overriding it. SPEC §9.1, §16.3.
            return Invalid(
                $"Unsupported project field(s): {string.Join(", ", unknown.Keys)}.",
                ProjectErrorCode.UnsupportedField);
        }

        // Captured once from the validated value so the initializer reads the normalized form rather than
        // asserting non-null on an optional request property.
        if (IdentifierRules.Normalize(request?.DisplayName, out var problem) is not { } displayName)
        {
            return problem switch
            {
                IdentifierProblem.Missing => Invalid(
                    "A project 'displayName' is required.", ProjectErrorCode.RequiredFieldMissing),
                IdentifierProblem.TooLong => Invalid(
                    $"'displayName' must be at most {ControlPlaneDbContext.MaxIdentifierLength} characters.",
                    ProjectErrorCode.FieldTooLong),
                IdentifierProblem.ControlCharacter => Invalid(
                    "'displayName' must not contain control characters.", ProjectErrorCode.InvalidCharacter),
                var other => throw new InvalidOperationException($"Unhandled identifier problem {other}."),
            };
        }

        var project = await store.CreateAsync(
            new NewProject
            {
                // The id is database-assigned and never client-supplied. SPEC §9.1.
                OwnerActorId = actorId,
                DisplayName = displayName,
                CreatedAt = timeProvider.GetUtcNow(),
            },
            cancellationToken);

        return TypedResults.Created($"/v1/projects/{project.ProjectId}", ProjectResponse.FromDomain(project));
    }

    private static IResult Invalid(string detail, ProjectErrorCode code) =>
        Results.Problem(
            title: "Invalid project",
            detail: detail,
            statusCode: StatusCodes.Status400BadRequest,
            extensions: new Dictionary<string, object?> { ["reason"] = code.ToString() });
}
