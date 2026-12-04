using System.Security.Claims;
using ForgeFleet.ControlPlane.Persistence;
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
        foreach (var (name, value) in new[]
        {
            (nameof(request.TaskId), request.TaskId),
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

        var now = timeProvider.GetUtcNow();
        if (ResolveDeadline(request, now, out var deadline) is { } deadlineError)
        {
            return Invalid(deadlineError, AgentRunErrorCode.InvalidDeadline);
        }

        var newRun = new NewAgentRun
        {
            // Server-assigned, never client-supplied. SPEC §9.1.
            RunId = $"run-{Guid.NewGuid():n}",
            TaskId = request.TaskId!.Trim(),
            AgentId = request.AgentId!.Trim(),
            // A run is one attempt, so a retry under a fresh key still collides on the attempt
            // rather than minting a second run for work that was already accepted. SPEC §10, §16.4.
            AttemptId = request.AttemptId!.Trim(),
            Deadline = deadline,
            CreatedAt = now,
            IdempotencyKey = idempotencyKey.Trim(),
            ActorId = actorId,
        };

        return (await store.CreateAsync(newRun, now, cancellationToken)) switch
        {
            CreateRunResult.Created created => Created(created.Run),
            CreateRunResult.Replayed replay => Replay(replay.Run),
            CreateRunResult.Conflicted conflict => Conflict(conflict.Reason),
            CreateRunResult.Rejected rejected => Rejection(rejected.Reason),
            var other => throw new InvalidOperationException($"Unhandled create result {other.GetType().Name}."),
        };
    }

    private static async Task<IResult> InspectAsync(
        string runId,
        ClaimsPrincipal user,
        IAgentRunStore store,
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

        var record = await store.FindAsync(runId, cancellationToken);
        return record is null
            ? NotFound(runId)
            : Results.Ok(AgentRunInspectionResponse.FromRecord(record));
    }

    /// <summary>
    /// <c>404</c> for an unknown run. The detail says only that no such run exists: this build has
    /// no project or owner scoping, so it would be false to imply the caller merely cannot see a run
    /// that is there. §12.3 lists <c>404</c> for "run not accessible", which becomes accurate when
    /// scoping lands; until then the text does not claim an authorization check that is not
    /// implemented. SPEC §9.1, §12.3.
    /// </summary>
    private static IResult NotFound(string runId) =>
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
    private static Created<AgentRunCreatedResponse> Created(AgentRunRecord record) =>
        TypedResults.Created(
            $"/v1/agent-runs/{record.RunId}",
            AgentRunCreatedResponse.FromRecord(record));

    /// <summary>
    /// <c>200</c> for a retry. Nothing was created on this request, so answering <c>201</c> would
    /// claim a resource that already existed. <see cref="Results.Ok{T}"/> carries no body-less
    /// <c>Location</c>; the run id in the body is where the caller gets the address in this case.
    /// SPEC §16.4.
    /// </summary>
    private static Ok<AgentRunCreatedResponse> Replay(AgentRunRecord record) =>
        TypedResults.Ok(AgentRunCreatedResponse.FromRecord(record));

    /// <summary>
    /// <c>409</c> for a create that contradicts the run the attempt already has. §12.3 lists
    /// <c>409</c> for a state conflict, and the <c>reason</c> extension is the stable code a client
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

    private static AgentRunErrorCode CodeFor(CreateRunConflictReason reason) => reason switch
    {
        CreateRunConflictReason.AttemptAlreadyHasRun => AgentRunErrorCode.AttemptAlreadyHasRun,
        CreateRunConflictReason.ReplayOfExpiredRun => AgentRunErrorCode.ReplayOfExpiredRun,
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
    private static IResult? ValidateIdentifier(string name, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return Invalid($"A '{name}' is required.", AgentRunErrorCode.RequiredFieldMissing);
        }

        if (value.Trim().Length > ControlPlaneDbContext.MaxIdentifierLength)
        {
            return Invalid(
                $"'{name}' must be at most {ControlPlaneDbContext.MaxIdentifierLength} characters.",
                AgentRunErrorCode.FieldTooLong);
        }

        // Judged on the trimmed value, because that is what gets stored: incidental padding is
        // harmless, but a control character inside the identifier is not something to write.
        var stored = value.Trim();
        if (stored.AsSpan().IndexOfAnyInRange('\0', '\u001f') >= 0
            || stored.Contains('\u007f', StringComparison.Ordinal))
        {
            return Invalid($"'{name}' must not contain control characters.", AgentRunErrorCode.InvalidCharacter);
        }

        return null;
    }

    private static IResult Invalid(string detail, AgentRunErrorCode code) =>
        Results.Problem(
            title: "Invalid run",
            detail: detail,
            statusCode: StatusCodes.Status400BadRequest,
            extensions: Reason(code));

}
