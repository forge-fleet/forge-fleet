using System.Security.Claims;
using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.ControlPlane.Workers;

/// <summary>
/// The worker registration surface: register or refresh, heartbeat, and deregister. It is the smallest
/// thing that makes a worker a platform entity rather than a bearer token — the Control Plane can now
/// say whether it may be offered work, and refuse a claim when the answer is no. SPEC §10, §19.
/// </summary>
/// <remarks>
/// Identity is the Development JWT's subject (ADR-0003), and the path's <c>workerId</c> must equal it,
/// so one authenticated worker cannot register, beat, or deregister under another's name. The id is
/// never read from the body: accepting it there is the SEC-06 substitution the lease API already
/// refuses (ADR-0025).
/// <para>
/// Registration appends no <c>AgentEvent</c>. That log is a per-run ordered stream
/// (ADR-0023), and a worker belongs to no run; inventing a run id or an event name to fit would be the
/// silent substitution SPEC §16.3 forbids. The gap is recorded in ADR-0023 and §27 instead.
/// </para>
/// </remarks>
public static class WorkerEndpoints
{
    public static IEndpointRouteBuilder MapWorkerEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPut("/v1/workers/{workerId}", RegisterAsync);
        endpoints.MapPost("/v1/workers/{workerId}/heartbeat", HeartbeatAsync);
        endpoints.MapDelete("/v1/workers/{workerId}", DeregisterAsync);
        return endpoints;
    }

    /// <summary>
    /// <c>200</c> with the stored worker, or <c>201</c> when the registration created it. A refresh is
    /// not a creation, so a restarting worker sees the same identity rather than a new one. SPEC §10.
    /// </summary>
    private static async Task<IResult> RegisterAsync(
        string workerId,
        RegisterWorkerRequest? request,
        ClaimsPrincipal user,
        IWorkerStore store,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        if (WorkerIdentity.Authorize(user, workerId) is { } refusal)
        {
            return refusal;
        }

        // The id is the primary key of a bounded column, so a value the database cannot store is a bad
        // request here rather than a 500 from the insert. SPEC §12.3, §16.3.
        if (ValidateWorkerId(workerId) is { } invalidId)
        {
            return invalidId;
        }

        if (request?.UnknownFields is { Count: > 0 } unknown)
        {
            return Problem(
                "Unsupported worker registration field(s): " + string.Join(", ", unknown.Keys) + ".",
                WorkerErrorCode.InvalidRequest,
                StatusCodes.Status400BadRequest);
        }

        var state = request?.State ?? WorkerState.Ready;
        if (state is not (WorkerState.Ready or WorkerState.Draining))
        {
            // A worker assigns Unready to itself at its peril: it is the platform's refusal, and a
            // worker able to set it could also clear it, defeating the gate. SPEC §16.3, ADR-0025.
            return Problem(
                $"A worker may register as Ready or Draining, not {state}. Unready is the platform's verdict.",
                WorkerErrorCode.UnsupportedState,
                StatusCodes.Status400BadRequest);
        }

        var capabilities = request?.Capabilities ?? [];
        if (capabilities.Any(string.IsNullOrWhiteSpace))
        {
            return Problem(
                "A capability name must be non-blank; omit the list to advertise nothing.",
                WorkerErrorCode.InvalidRequest,
                StatusCodes.Status400BadRequest);
        }

        var registration = new WorkerRegistration
        {
            State = state,
            Capabilities = capabilities,
            EgressPolicyRevision = request?.EgressPolicyRevision,
        };

        var (stored, created) = await store.RegisterAsync(
            workerId,
            registration,
            timeProvider.GetUtcNow(),
            cancellationToken);

        var response = WorkerResponse.FromDomain(stored);

        return created
            ? TypedResults.Created($"/v1/workers/{workerId}", response)
            : TypedResults.Ok(response);
    }

    /// <summary>
    /// <c>200</c> with the state the platform assigns. A heartbeat from an unregistered worker is
    /// <c>404</c> rather than a created row: a heartbeat does not prove identity to the platform, so it
    /// cannot register a worker that never did. SPEC §19, ADR-0025.
    /// </summary>
    private static async Task<IResult> HeartbeatAsync(
        string workerId,
        ClaimsPrincipal user,
        IWorkerStore store,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        if (WorkerIdentity.Authorize(user, workerId) is { } refusal)
        {
            return refusal;
        }

        var stored = await store.HeartbeatAsync(workerId, timeProvider.GetUtcNow(), cancellationToken);

        return stored is null
            ? Problem(
                $"Worker '{workerId}' is not registered; register before heartbeating.",
                WorkerErrorCode.WorkerNotRegistered,
                StatusCodes.Status404NotFound)
            : TypedResults.Ok(WorkerResponse.FromDomain(stored));
    }

    /// <summary>
    /// <c>204</c> once the worker is gone, whether or not it was registered: a shutting-down worker
    /// cannot know whether its deregistration already landed, exactly as with a lease release.
    /// SPEC §16.4, ADR-0025.
    /// </summary>
    private static async Task<IResult> DeregisterAsync(
        string workerId,
        ClaimsPrincipal user,
        IWorkerStore store,
        CancellationToken cancellationToken)
    {
        if (WorkerIdentity.Authorize(user, workerId) is { } refusal)
        {
            return refusal;
        }

        await store.DeregisterAsync(workerId, cancellationToken);
        return Results.NoContent();
    }

    private static IResult? ValidateWorkerId(string workerId) =>
        IdentifierRules.Check(workerId) switch
        {
            null => null,
            IdentifierProblem.TooLong => Problem(
                $"A worker id must be at most {Persistence.ControlPlaneDbContext.MaxIdentifierLength} characters.",
                WorkerErrorCode.FieldTooLong,
                StatusCodes.Status400BadRequest),
            IdentifierProblem.ControlCharacter => Problem(
                "A worker id must not contain control characters.",
                WorkerErrorCode.InvalidCharacter,
                StatusCodes.Status400BadRequest),
            // The path segment is non-empty by routing, so Missing cannot arise.
            IdentifierProblem.Missing => Problem(
                "A worker id is required.",
                WorkerErrorCode.InvalidRequest,
                StatusCodes.Status400BadRequest),
            var problem => throw new InvalidOperationException($"Unhandled identifier problem {problem}."),
        };

    private static IResult Problem(string detail, WorkerErrorCode code, int statusCode) =>
        Results.Problem(
            title: "Worker request refused",
            detail: detail,
            statusCode: statusCode,
            extensions: new Dictionary<string, object?> { ["reason"] = code.ToString() });
}
