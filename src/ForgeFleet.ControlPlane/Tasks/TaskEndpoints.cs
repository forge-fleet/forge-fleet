using System.Security.Claims;
using ForgeFleet.Contracts.Tasks;
using ForgeFleet.ControlPlane.Audit;
using ForgeFleet.ControlPlane.Authorization;
using ForgeFleet.ControlPlane.Projects;
using Microsoft.AspNetCore.Mvc;
namespace ForgeFleet.ControlPlane.Tasks;

/// <summary>
/// Task intake and reads: create a task with its revision 1, append a revision, and inspect one by id.
/// The task is a durable, versioned work item that a run later executes, so this surface records what
/// the operator asked for without scheduling or claiming anything. SPEC §11.1, §12.3.
/// </summary>
/// <remarks>
/// The instruction is stored as untrusted data and never executed, parsed, or interpreted here: intake
/// records a request, it does not act on it. SPEC §11.4.
/// <para>
/// The project is derived from the authenticated identity and never from the body; a path that names a
/// project other than the token's is <c>404</c>, the same answer an unknown id earns, so the path cannot
/// be used to probe which projects exist. SPEC §12.3, ADR-0030.
/// </para>
/// </remarks>
public static class TaskEndpoints
{
    public static IEndpointRouteBuilder MapTaskEndpoints(this IEndpointRouteBuilder endpoints)
    {
        // Creation is a named-capability decision, so the policy — not an `if` here — is what refuses a
        // token without it, and the pipeline's refusal is what the audit handler records. SPEC §9.1,
        // ADR-0031, ADR-0034.
        // Creating a task and replacing its requirements are both "hand the platform an instruction",
        // so one capability gates both. Gating creation alone would let a token without it change what
        // an agent was told while leaving the record of who authorized that change empty. SPEC §9.1,
        // ADR-0031, ADR-0034.
        endpoints
            .MapPost("/v1/projects/{projectId}/tasks", CreateAsync)
            .RequireAuthorization(ControlPlaneCapabilities.Tasks);
        endpoints
            .MapPost("/v1/tasks/{taskId}/revisions", AddRevisionAsync)
            .RequireAuthorization(ControlPlaneCapabilities.Tasks);
        endpoints.MapGet("/v1/tasks/{taskId}", InspectAsync);
        return endpoints;
    }

    /// <summary>
    /// <c>201</c> with the task in <see cref="TaskState.Proposed"/> at revision 1. Both are the server's
    /// assignment, not the caller's: the body cannot state a state or a revision number. SPEC §11.1.
    /// </summary>
    private static async Task<IResult> CreateAsync(
        long projectId,
        CreateTaskRequest? request,
        ClaimsPrincipal user,
        ITaskStore store,
        IProjectStore projects,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        if (OperatorIdentity.ActorIdOf(user) is not { } actorId)
        {
            return Unauthenticated("Creating a task needs an authenticated operator identity.");
        }

        if (request?.UnknownFields is { Count: > 0 } unknown)
        {
            // A client-supplied state, id, or revision would be a claim the server never honours;
            // refusing it is clearer than silently overriding it. SPEC §11.1, §16.3.
            return Invalid(
                $"Unsupported task field(s): {string.Join(", ", unknown.Keys)}.",
                TaskErrorCode.UnsupportedField);
        }

        if (await ResolveProject(user, projects, projectId, cancellationToken) is { } refusal)
        {
            return refusal;
        }

        if (TaskTextRules.NormalizeInstruction(request?.Instruction, out var instructionProblem) is not { } instruction)
        {
            return RefuseField("instruction", instructionProblem);
        }

        if (TaskTextRules.NormalizeIdentifier(request?.RepositoryUrl, out var urlProblem) is not { } repositoryUrl)
        {
            return RefuseField("repositoryUrl", urlProblem);
        }

        if (TaskTextRules.NormalizeIdentifier(request?.Branch, out var branchProblem) is not { } branch)
        {
            return RefuseField("branch", branchProblem);
        }

        // The pipeline already proved the capability for this gated route, so the allowance is a fact the
        // handler can state rather than re-derive. It is committed by the store with the task, so an insert
        // that fails leaves no audit row claiming it was permitted. LC-08, ADR-0034.
        var allowance = new AuditAllowance(actorId, ControlPlaneCapabilities.Tasks);

        var created = await store.CreateAsync(
            new NewTask
            {
                // The id is database-assigned and the project comes from the proved claim, never the body.
                ProjectId = projectId,
                Instruction = instruction,
                RepositoryUrl = repositoryUrl,
                Branch = branch,
                CreatedAt = timeProvider.GetUtcNow(),
            },
            allowance,
            cancellationToken);

        return TypedResults.Created($"/v1/tasks/{created.TaskId}", TaskResponse.FromDomain(created));
    }

    /// <summary>
    /// Appends a revision to a task and returns it as it now reads. The new revision is a new row at the
    /// next number, so revision 1 is never mutated. SPEC §11.1.
    /// </summary>
    private static async Task<IResult> AddRevisionAsync(
        long taskId,
        CreateTaskRequest? request,
        ClaimsPrincipal user,
        ITaskStore store,
        IProjectStore projects,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        if (OperatorIdentity.ActorIdOf(user) is not { } actorId)
        {
            return Unauthenticated("Revising a task needs an authenticated operator identity.");
        }

        if (request?.UnknownFields is { Count: > 0 } unknown)
        {
            return Invalid(
                $"Unsupported task field(s): {string.Join(", ", unknown.Keys)}.",
                TaskErrorCode.UnsupportedField);
        }

        // The task's project is the token's; there is no path project to agree with, so the token alone
        // decides which project the revision may reach. SPEC §12.3, ADR-0030.
        var resolution = await ProjectIdentity.ResolveAsync(user, projects, cancellationToken);
        if (resolution is not ProjectResolution.Resolved project)
        {
            return resolution switch
            {
                ProjectResolution.Refused refused => refused.Refusal,
                _ => throw new InvalidOperationException($"Unhandled project resolution {resolution.GetType().Name}."),
            };
        }

        if (TaskTextRules.NormalizeInstruction(request?.Instruction, out var instructionProblem) is not { } instruction)
        {
            return RefuseField("instruction", instructionProblem);
        }

        if (TaskTextRules.NormalizeIdentifier(request?.RepositoryUrl, out var urlProblem) is not { } repositoryUrl)
        {
            return RefuseField("repositoryUrl", urlProblem);
        }

        if (TaskTextRules.NormalizeIdentifier(request?.Branch, out var branchProblem) is not { } branch)
        {
            return RefuseField("branch", branchProblem);
        }

        var task = await store.AddRevisionAsync(
            new NewTaskRevision
            {
                TaskId = taskId,
                ProjectId = project.ProjectId,
                Instruction = instruction,
                RepositoryUrl = repositoryUrl,
                Branch = branch,
                CreatedAt = timeProvider.GetUtcNow(),
            },
            // The same allowance the create path commits, so replacing a task's requirements is
            // audited with the revision it authorized. LC-08, ADR-0034.
            new AuditAllowance(actorId, ControlPlaneCapabilities.Tasks),
            cancellationToken);

        return task is null
            ? NotFound(taskId)
            : TypedResults.Ok(TaskResponse.FromDomain(task));
    }

    /// <summary>
    /// <c>200</c> with the task, or <c>404</c> when it is not in the caller's project. SPEC §12.3,
    /// ADR-0030.
    /// </summary>
    private static async Task<IResult> InspectAsync(
        long taskId,
        ClaimsPrincipal user,
        ITaskStore store,
        IProjectStore projects,
        CancellationToken cancellationToken)
    {
        if (OperatorIdentity.ActorIdOf(user) is null)
        {
            return Unauthenticated("Reading a task needs an authenticated operator identity.");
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

        var task = await store.FindAsync(taskId, project.ProjectId, cancellationToken);
        return task is null ? NotFound(taskId) : TypedResults.Ok(TaskResponse.FromDomain(task));
    }

    /// <summary>
    /// The refusal to return when the token may not act in the path's project, or <see langword="null"/>
    /// when it may. A path project other than the token's is <c>404</c>: the same answer an unknown id
    /// earns, so the route cannot be used to discover which projects exist. SPEC §12.3, ADR-0030.
    /// </summary>
    private static async Task<IResult?> ResolveProject(
        ClaimsPrincipal user,
        IProjectStore projects,
        long pathProjectId,
        CancellationToken cancellationToken)
    {
        var resolution = await ProjectIdentity.ResolveAsync(user, projects, cancellationToken);
        return resolution switch
        {
            ProjectResolution.Refused refused => refused.Refusal,
            ProjectResolution.Resolved project when project.ProjectId == pathProjectId => null,
            ProjectResolution.Resolved => NotFound(pathProjectId),
            _ => throw new InvalidOperationException($"Unhandled project resolution {resolution.GetType().Name}."),
        };
    }

    private static IResult RefuseField(string name, TaskFieldProblem? problem) => problem switch
    {
        TaskFieldProblem.Missing => Invalid(
            $"A task '{name}' is required.", TaskErrorCode.RequiredFieldMissing),
        TaskFieldProblem.TooLong => Invalid(
            $"'{name}' is longer than this API accepts.",
            TaskErrorCode.FieldTooLong),
        // A control character, not a NUL specifically: an instruction refuses only U+0000 because prose may
        // hold tabs and newlines, while repositoryUrl and branch refuse the whole control range the
        // identifier rules reject (IdentifierRules). One message must be true for both. SPEC §16.3.
        TaskFieldProblem.InvalidCharacter => Invalid(
            $"'{name}' must not contain a control character.", TaskErrorCode.InvalidCharacter),
        null => throw new InvalidOperationException("A normalized field cannot have no problem."),
        _ => throw new InvalidOperationException($"Unhandled task field problem {problem.Value}."),
    };

    private static IResult Unauthenticated(string detail) =>
        Results.Problem(
            title: "Authentication required",
            detail: detail,
            statusCode: StatusCodes.Status401Unauthorized);

    private static IResult NotFound(long taskId) =>
        Results.Problem(
            title: "Task not found",
            detail: $"No task '{taskId}' exists in the caller's project.",
            statusCode: StatusCodes.Status404NotFound);

    private static IResult Invalid(string detail, TaskErrorCode code) =>
        Results.Problem(
            title: "Invalid task",
            detail: detail,
            statusCode: StatusCodes.Status400BadRequest,
            extensions: new Dictionary<string, object?> { ["reason"] = code.ToString() });
}
