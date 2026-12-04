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
            return Invalid("A run body is required.");
        }

        // A retried create must return the run it already made rather than mint a second one for the
        // attempt, so the key is required. The header is where SPEC §12.3 documents it.
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            return Invalid("An 'Idempotency-Key' header is required; a retry without one cannot be recognized. SPEC §16.4.");
        }

        if (request.UnknownFields is { Count: > 0 } unknown)
        {
            // Silently dropping these would let a client believe it set its own state or version,
            // or that a body-level key was honoured. SPEC §9.1, §16.3.
            return Invalid($"Unsupported run field(s): {string.Join(", ", unknown.Keys)}.");
        }

        foreach (var (name, value) in new[]
        {
            (nameof(request.TaskId), request.TaskId),
            (nameof(request.AgentId), request.AgentId),
            (nameof(request.AttemptId), request.AttemptId),
        })
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return Invalid($"A '{name}' is required.");
            }
        }

        var now = timeProvider.GetUtcNow();
        if (ResolveDeadline(request, now, out var deadline) is { } deadlineError)
        {
            return Invalid(deadlineError);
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

        return (await store.CreateAsync(newRun, cancellationToken)) switch
        {
            CreateRunResult.Created created => Created(created.Run),
            CreateRunResult.Replayed replay => Replay(replay.Run),
            CreateRunResult.Conflicted conflict => Rejected(conflict.Reason),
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
            ? Results.Problem(
                title: "Run not found",
                detail: $"No agent run '{runId}' is visible to this caller.",
                statusCode: StatusCodes.Status404NotFound)
            : Results.Ok(AgentRunInspectionResponse.FromRecord(record));
    }

    /// <summary>
    /// Resolves the run's deadline from an absolute deadline or a duration. Supplying both, or a
    /// deadline already in the past, is refused rather than guessed at, because the deadline is what
    /// bounds the attempt (SPEC §3). Supplying neither takes the server default, which is still a
    /// bound rather than an unbounded run.
    /// </summary>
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
            if (absolute <= now)
            {
                deadline = default;
                return "The 'deadline' has already passed; every run has a bounded lifetime that starts when it is created. SPEC §3.";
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
    /// claim a resource that already existed. SPEC §16.4.
    /// </summary>
    private static Ok<AgentRunCreatedResponse> Replay(AgentRunRecord record) =>
        TypedResults.Ok(AgentRunCreatedResponse.FromRecord(record));

    private static IResult Rejected(CreateRunConflictReason reason) => reason switch
    {
        CreateRunConflictReason.AttemptAlreadyHasRun => Results.Problem(
            title: "Run already exists for this attempt",
            detail: "The attempt already has a run. A run is one attempt's execution, so creating a second one is refused. Reuse the existing run id. SPEC §10, §16.4.",
            statusCode: StatusCodes.Status409Conflict,
            extensions: new Dictionary<string, object?>
            {
                ["reason"] = reason.ToString(),
            }),
        _ => throw new InvalidOperationException($"Unhandled conflict reason {reason}."),
    };

    private static IResult Invalid(string detail) =>
        Results.Problem(title: "Invalid run", detail: detail, statusCode: StatusCodes.Status400BadRequest);
}
