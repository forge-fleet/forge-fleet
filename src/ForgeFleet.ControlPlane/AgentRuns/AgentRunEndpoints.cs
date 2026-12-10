using System.Diagnostics;
using System.Security.Claims;
using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.ControlPlane.Observability;
using ForgeFleet.ControlPlane.Persistence;
using ForgeFleet.ControlPlane.Projects;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;

namespace ForgeFleet.ControlPlane.AgentRuns;

/// <summary>
/// Run creation and inspection from SPEC §12.3. Creating a run is the only way a run comes into
/// existence, and inspection reports what was persisted. Neither endpoint acts on the run: assigning
/// a lease and moving <c>Pending → Starting</c> is the Worker's job, so a run that sits
/// <c>Pending</c> is the correct output here.
/// </summary>
public static class AgentRunEndpoints
{
    /// <summary>
    /// The lifetime applied when the request supplies neither a deadline nor a duration. It is a
    /// default, not a promise of unbounded life: every attempt has a bounded lifetime (SPEC §3), and
    /// a request that asks for neither is still bounded by policy rather than by accident.
    /// </summary>
    public static readonly TimeSpan DefaultRunLifetime = TimeSpan.FromMinutes(90);

    /// <summary>
    /// The longest lifetime a request may ask for. A duration or deadline beyond this is refused
    /// rather than clamped, because silently shortening it would run the attempt for less time than
    /// the caller planned for. SPEC §3, §19.1.
    /// </summary>
    /// <remarks>
    /// This is the illustrative <c>execution.maxDurationSeconds</c> of SPEC §16.9 (5400 s = 90 min),
    /// and the same local deadline §19.1 names. It moves with the <c>AgentLifecyclePolicy</c> CRD when
    /// that becomes the source of truth; today it is a constant because no policy store exists.
    /// </remarks>
    public static readonly TimeSpan MaxRunLifetime = TimeSpan.FromMinutes(90);

    public static IEndpointRouteBuilder MapAgentRunEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/v1/agent-runs", CreateAsync);
        endpoints.MapGet("/v1/agent-runs/{runId}", InspectAsync);
        return endpoints;
    }

    private static async Task<IResult> CreateAsync(
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
        CreateAgentRunRequest? request,
        ClaimsPrincipal user,
        IAgentRunStore store,
        IProjectStore projects,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        // The actor comes from the authenticated identity, never from the body. Refusing anonymous
        // callers keeps run creation tied to validated authentication, the same way command
        // submission is. SPEC §9.1, ADR-0003.
        if (OperatorIdentity.ActorIdOf(user) is not { } actorId)
        {
            return Results.Problem(
                title: "Authentication required",
                detail: "Creating a run needs an authenticated operator identity. Authentication is not configured yet (ADR-0003).",
                statusCode: StatusCodes.Status401Unauthorized);
        }

        if (request is null)
        {
            return Invalid("A run body is required.", AgentRunErrorCode.RequiredFieldMissing);
        }

        // A retried create must return the run it already made rather than mint a second one for the
        // attempt, so the key is required. The header is where SPEC §12.3 documents it.
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            return Invalid(
                "An 'Idempotency-Key' header is required; a retry without one cannot be recognized. SPEC §16.4.",
                AgentRunErrorCode.RequiredFieldMissing);
        }

        if (request.UnknownFields is { Count: > 0 } unknown)
        {
            // Silently dropping these would let a client believe it set its own state or version,
            // or that a body-level key was honoured. SPEC §9.1, §16.3.
            return Invalid(
                $"Unsupported run field(s): {string.Join(", ", unknown.Keys)}.",
                AgentRunErrorCode.UnsupportedField);
        }

        // Everything the store would otherwise reject deep in the insert is refused here, as an
        // explicit error rather than a 500: a value the database cannot store is a bad request, and
        // §16.3 rules out silently truncating it. That covers length, a control character such as a
        // NUL the text column cannot hold, and blankness. SPEC §16.3.
        // The task id and requirements revision are minted keys, not external text identifiers: a
        // non-positive value cannot name a task or revision, so it is refused before any lookup. SPEC §10.
        if (request.TaskId is not { } taskId || taskId <= 0)
        {
            return Invalid(
                "A positive 'taskId' is required.",
                AgentRunErrorCode.RequiredFieldMissing);
        }

        if (request.RequirementsRevision is not { } requirementsRevision || requirementsRevision <= 0)
        {
            return Invalid(
                "A positive 'requirementsRevision' is required.",
                AgentRunErrorCode.RequiredFieldMissing);
        }

        foreach (var (name, value) in new[]
        {
            (nameof(request.AgentId), request.AgentId),
            (nameof(request.AttemptId), request.AttemptId),
        })
        {
            if (ValidateIdentifier(name, value) is { } invalidIdentifier)
            {
                return invalidIdentifier;
            }
        }

        if (ValidateIdentifier("Idempotency-Key", idempotencyKey) is { } invalidKey)
        {
            return invalidKey;
        }

        // Normalized once here, so the initializer reads the stored form rather than re-asserting
        // non-null on an optional request property. ValidateIdentifier already refused a non-normalizable
        // value, so a null here is unreachable; the checks keep that a compiler-visible fact.
        if (IdentifierRules.Normalize(request.AgentId, out _) is not { } agentId
            || IdentifierRules.Normalize(request.AttemptId, out _) is not { } attemptId)
        {
            return Invalid("A run must name an agent and an attempt.", AgentRunErrorCode.RequiredFieldMissing);
        }

        var createKey = idempotencyKey.Trim();

        // The project is derived from the authenticated identity and proved against its ownership, never
        // taken from the body: a caller with no project claim, or one naming a project it does not own,
        // is refused 403 rather than defaulted into some project. SPEC §9.1, ADR-0030.
        var resolution = await ProjectIdentity.ResolveAsync(user, projects, cancellationToken);
        if (resolution is not ProjectResolution.Resolved project)
        {
            return resolution switch
            {
                ProjectResolution.Refused refused => refused.Refusal,
                _ => throw new InvalidOperationException($"Unhandled project resolution {resolution.GetType().Name}."),
            };
        }

        var now = timeProvider.GetUtcNow();
        if (ResolveDeadline(request, now, out var deadline) is { } deadlineError)
        {
            return Invalid(deadlineError, AgentRunErrorCode.InvalidDeadline);
        }

        var newRun = new NewAgentRun
        {
            // The run id is assigned by the database on insert, never here. SPEC §9.1.
            ProjectId = project.ProjectId,
            TaskId = taskId,
            RequirementsRevision = requirementsRevision,
            AgentId = agentId,
            // A run is one attempt, so a retry under a fresh key still collides on the attempt
            // rather than minting a second run for work that was already accepted. SPEC §10, §16.4.
            AttemptId = attemptId,
            Deadline = deadline,
            CreatedAt = now,
            IdempotencyKey = createKey,
            ActorId = actorId,
        };

        return (await store.CreateAsync(newRun, now, cancellationToken)) switch
        {
            CreateRunResult.Created created => Created(created.Run),
            CreateRunResult.Replayed replay => Replay(replay.Run),
            CreateRunResult.Conflicted conflict => Conflict(conflict.Reason),
            CreateRunResult.TaskNotFound => TaskNotFound(),
            CreateRunResult.Rejected rejected => Rejection(rejected.Reason),
            var other => throw new InvalidOperationException($"Unhandled create result {other.GetType().Name}."),
        };
    }

    private static async Task<IResult> InspectAsync(
        long runId,
        ClaimsPrincipal user,
        IAgentRunStore store,
        IProjectStore projects,
        CancellationToken cancellationToken)
    {
        // Inspection is authorized like submission: an anonymous caller learns nothing about runs.
        if (OperatorIdentity.ActorIdOf(user) is null)
        {
            return Results.Problem(
                title: "Authentication required",
                detail: "Run inspection needs an authenticated operator identity. Authentication is not configured yet (ADR-0003).",
                statusCode: StatusCodes.Status401Unauthorized);
        }

        // A caller whose token names no project it owns has nothing to inspect; it is refused rather
        // than shown an empty result. SPEC §9.1, ADR-0030.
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
            return NotFound(runId);
        }

        // The span carries the run, attempt, task, and state from the allowlist, so a slow inspection is
        // traceable back to the run without reading its payload. SPEC §16.11, §19.2.
        ObservabilityActivity.Annotate(Activity.Current, run);
        return Results.Ok(AgentRunInspectionResponse.FromDomain(run));
    }

    /// <summary>
    /// <c>404</c> for an unknown run <em>or one in another project</em>. Both are one answer on
    /// purpose: §12.3 lists <c>404</c> for "run not accessible", and a <c>403</c> would confirm that
    /// the id exists, which is the enumeration oracle the project scoping closes. SPEC §9.1, §12.3,
    /// ADR-0030.
    /// </summary>
    private static IResult NotFound(long runId) =>
        Results.Problem(
            title: "Run not found",
            detail: $"No agent run '{runId}' exists.",
            statusCode: StatusCodes.Status404NotFound,
            extensions: Reason(AgentRunErrorCode.RunNotFound));

    /// <summary>
    /// Resolves the run's deadline from an absolute deadline or a duration. Supplying both, or a
    /// deadline farther out than policy allows, is refused rather than guessed at, because the
    /// deadline is what bounds the attempt (SPEC §3, §19.1). Supplying neither takes the server
    /// default, which is itself the policy maximum.
    /// </summary>
    /// <remarks>
    /// A deadline in the past is deliberately not refused here. Only the store can see whether this
    /// request is a fresh create or a replay of the attempt's existing run, and a late replay must
    /// still be answered from the stored row; the store judges expiry once it knows which case it
    /// has. Refusing it here first would turn every late retry into a <c>400</c>.
    /// </remarks>
    /// <returns>Why the request was refused, or <see langword="null"/> when it was accepted.</returns>
    private static string? ResolveDeadline(
        CreateAgentRunRequest request,
        DateTimeOffset now,
        out DateTimeOffset deadline)
    {
        if (request.Deadline is not null && request.DurationMinutes is not null)
        {
            deadline = default;
            return "Supply either 'deadline' or 'durationMinutes', not both.";
        }

        if (request.Deadline is { } absolute)
        {
            if (absolute - now > MaxRunLifetime)
            {
                deadline = default;
                return $"The 'deadline' is farther out than the {MaxRunLifetime.TotalMinutes:0}-minute maximum run lifetime. SPEC §19.1.";
            }

            deadline = absolute;
            return null;
        }

        if (request.DurationMinutes is { } minutes)
        {
            if (minutes <= 0)
            {
                deadline = default;
                return "The 'durationMinutes' must be positive.";
            }

            if (minutes > MaxRunLifetime.TotalMinutes)
            {
                deadline = default;
                return $"The 'durationMinutes' must be at most {MaxRunLifetime.TotalMinutes:0}; every attempt has a bounded lifetime. SPEC §3, §19.1.";
            }

            deadline = now.AddMinutes(minutes);
            return null;
        }

        deadline = now + DefaultRunLifetime;
        return null;
    }

    /// <summary><c>201</c> with the stored run and a <c>Location</c> header pointing at it.</summary>
    private static Created<AgentRunCreatedResponse> Created(AgentRun run) =>
        TypedResults.Created(
            $"/v1/agent-runs/{run.RunId}",
            AgentRunCreatedResponse.FromDomain(run));

    /// <summary>
    /// <c>200</c> for a retry. Nothing was created on this request, so answering <c>201</c> would
    /// claim a resource that already existed. <see cref="Results.Ok{T}"/> carries no body-less
    /// <c>Location</c>; the run id in the body is where the caller gets the address in this case.
    /// SPEC §16.4.
    /// </summary>
    private static Ok<AgentRunCreatedResponse> Replay(AgentRun run) =>
        TypedResults.Ok(AgentRunCreatedResponse.FromDomain(run));

    /// <summary>
    /// <c>409</c> for a create that contradicts the run the attempt already has, and <c>404</c> for a
    /// requirements revision the task never had. §12.3 lists <c>409</c> for a state conflict and <c>404</c>
    /// for something the caller cannot find, and the <c>reason</c> extension is the stable code a client
    /// branches on rather than the prose. SPEC §12.3.
    /// </summary>
    private static IResult Conflict(CreateRunConflictReason reason) => reason switch
    {
        CreateRunConflictReason.AttemptAlreadyHasRun => Results.Problem(
            title: "Run already exists for this attempt",
            detail: "The attempt already has a run. A run is one attempt's execution, so creating a second one is refused. Reuse the existing run id. SPEC §10, §16.4.",
            statusCode: StatusCodes.Status409Conflict,
            extensions: Reason(CodeFor(reason))),
        CreateRunConflictReason.ReplayOfExpiredRun => Results.Problem(
            title: "Run for this attempt has expired",
            detail: "This create matches the attempt's existing run, but that run is past its deadline. A run's lifetime does not restart, so start a new attempt rather than retrying this one. SPEC §3.",
            statusCode: StatusCodes.Status409Conflict,
            extensions: Reason(CodeFor(reason))),
        CreateRunConflictReason.RequirementsRevisionSuperseded => Results.Problem(
            title: "Requirements revision superseded",
            detail: "The task has a newer requirements revision. Create the run for the current revision rather than executing stale requirements. SPEC §11.1.",
            statusCode: StatusCodes.Status409Conflict,
            extensions: Reason(CodeFor(reason))),
        CreateRunConflictReason.RequirementsRevisionNotFound => Results.Problem(
            title: "Requirements revision not found",
            detail: "The task has no requirements revision with that number. Name a revision that exists on the task; a future revision is not a superseded one. SPEC §11.1.",
            statusCode: StatusCodes.Status404NotFound,
            extensions: Reason(CodeFor(reason))),
        CreateRunConflictReason.TaskRevisionAlreadyHasRun => Results.Problem(
            title: "Task revision already has a run",
            detail: "This requirements revision already has a run. A revision is executed at most once; use the existing run or append a new task revision. SPEC §11.1.",
            statusCode: StatusCodes.Status409Conflict,
            extensions: Reason(CodeFor(reason))),
        CreateRunConflictReason.TaskNotReady => Results.Problem(
            title: "Task is not ready for a run",
            detail: "The task is no longer in a state that accepts a new run. Only a Proposed or Ready task can be bound to a run. SPEC §11.1.",
            statusCode: StatusCodes.Status409Conflict,
            extensions: Reason(CodeFor(reason))),
        _ => throw new InvalidOperationException($"Unhandled conflict reason {reason}."),
    };

    /// <summary>
    /// <c>400</c> for a well-formed request that cannot be honoured as sent. An explicit refusal
    /// naming the reason, never a silent substitution. SPEC §3, §16.3.
    /// </summary>
    private static IResult Rejection(CreateRunRejectionReason reason) => reason switch
    {
        CreateRunRejectionReason.DeadlineNotInFuture => Results.Problem(
            title: "Invalid run deadline",
            detail: "The deadline has already passed; every run has a bounded lifetime that starts when it is created. SPEC §3.",
            statusCode: StatusCodes.Status400BadRequest,
            extensions: Reason(CodeFor(reason))),
        _ => throw new InvalidOperationException($"Unhandled rejection reason {reason}."),
    };

    /// <summary>
    /// The <c>reason</c> extension carrying a stable <see cref="AgentRunErrorCode"/>, so a client
    /// pins a code rather than prose. The internal reason enums name the decision; this is what goes
    /// over the wire. SPEC §12.3.
    /// </summary>
    private static Dictionary<string, object?> Reason(AgentRunErrorCode code) =>
        new() { ["reason"] = code.ToString() };

    /// <summary>
    /// <c>404</c> for a task that is unknown or belongs to another project. The same answer covers both,
    /// so the route cannot be used to discover another project's task ids. SPEC §12.3, ADR-0030.
    /// </summary>
    private static IResult TaskNotFound() =>
        Results.Problem(
            title: "Task not found",
            detail: "No task with that id exists in the caller's project.",
            statusCode: StatusCodes.Status404NotFound,
            extensions: Reason(AgentRunErrorCode.TaskNotFound));

    private static AgentRunErrorCode CodeFor(CreateRunConflictReason reason) => reason switch
    {
        CreateRunConflictReason.AttemptAlreadyHasRun => AgentRunErrorCode.AttemptAlreadyHasRun,
        CreateRunConflictReason.ReplayOfExpiredRun => AgentRunErrorCode.ReplayOfExpiredRun,
        CreateRunConflictReason.RequirementsRevisionSuperseded => AgentRunErrorCode.RequirementsRevisionSuperseded,
        CreateRunConflictReason.RequirementsRevisionNotFound => AgentRunErrorCode.RequirementsRevisionNotFound,
        CreateRunConflictReason.TaskRevisionAlreadyHasRun => AgentRunErrorCode.TaskRevisionAlreadyHasRun,
        CreateRunConflictReason.TaskNotReady => AgentRunErrorCode.TaskNotReady,
        _ => throw new InvalidOperationException($"Unhandled conflict reason {reason}."),
    };

    private static AgentRunErrorCode CodeFor(CreateRunRejectionReason reason) => reason switch
    {
        CreateRunRejectionReason.DeadlineNotInFuture => AgentRunErrorCode.DeadlineNotInFuture,
        _ => throw new InvalidOperationException($"Unhandled rejection reason {reason}."),
    };

    /// <summary>
    /// Checks one identifier against everything the stored column cannot take: absence, a length the
    /// 200-character column would reject, and a control character PostgreSQL's UTF-8 text type
    /// refuses (<c>22021</c>). Each is a <c>400</c> with a stable reason, never an unhandled <c>500</c>.
    /// SPEC §12.3, §16.3.
    /// </summary>
    /// <returns>The refusal to return, or <see langword="null"/> when the value is acceptable.</returns>
    private static IResult? ValidateIdentifier(string name, string? value) =>
        IdentifierRules.Check(value) switch
        {
            null => null,
            IdentifierProblem.Missing => Invalid($"A '{name}' is required.", AgentRunErrorCode.RequiredFieldMissing),
            IdentifierProblem.TooLong => Invalid(
                $"'{name}' must be at most {ControlPlaneDbContext.MaxIdentifierLength} characters.",
                AgentRunErrorCode.FieldTooLong),
            IdentifierProblem.ControlCharacter => Invalid(
                $"'{name}' must not contain control characters.",
                AgentRunErrorCode.InvalidCharacter),
            var problem => throw new InvalidOperationException($"Unhandled identifier problem {problem}."),
        };

    private static IResult Invalid(string detail, AgentRunErrorCode code) =>
        Results.Problem(
            title: "Invalid run",
            detail: detail,
            statusCode: StatusCodes.Status400BadRequest,
            extensions: Reason(code));

}
