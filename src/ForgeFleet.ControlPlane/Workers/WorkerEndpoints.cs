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
        // request here rather than a 500 from the insert. The normalized form is what is stored and what
        // identity was compared on, so padding cannot slip a longer value past the column. SPEC §12.3.
        if (NormalizeWorkerId(workerId, out var invalidId) is not { } normalizedWorkerId)
        {
            return invalidId!;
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

        // A capability is stored as a text[] element, so it is subject to the same column rules as an
        // identifier: a NUL is a 22021 the insert would surface as a 500. Judged here, as the run API
        // already does for its identifiers (SPEC §16.3).
        var capabilities = request?.Capabilities ?? [];
        if (ValidateCapabilities(capabilities) is { } invalidCapability)
        {
            return invalidCapability;
        }

        var registration = new WorkerRegistration
        {
            State = state,
            // Store the normalized form so a padded name and its trimmed form are one capability and
            // the array holds exactly what was validated.
            Capabilities = [.. capabilities.Select(c => IdentifierRules.Normalize(c, out _)!)],
            EgressPolicyRevision = request?.EgressPolicyRevision,
        };

        var (stored, created) = await store.RegisterAsync(
            normalizedWorkerId,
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

        // A heartbeat never creates a row, so a value that could never have been registered is refused
        // on the same rule rather than looked up under a form the store would never have written.
        if (NormalizeWorkerId(workerId, out var invalidId) is not { } normalizedWorkerId)
        {
            return invalidId!;
        }

        var stored = await store.HeartbeatAsync(normalizedWorkerId, timeProvider.GetUtcNow(), cancellationToken);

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

        if (NormalizeWorkerId(workerId, out var invalidId) is not { } normalizedWorkerId)
        {
            return invalidId!;
        }

        await store.DeregisterAsync(normalizedWorkerId, cancellationToken);
        return Results.NoContent();
    }

    /// <summary>
    /// The stored form of the path id, or the refusal when it is unacceptable. Identity is checked raw
    /// by <see cref="WorkerIdentity"/> before this runs, so a padded path is already <c>403</c>; this
    /// still normalizes defence-in-depth and enforces the column width on the raw value, so no route
    /// can store something the column would reject. SPEC §12.3, §16.3.
    /// </summary>
    private static string? NormalizeWorkerId(string rawWorkerId, out IResult? refusal)
    {
        refusal = null;
        var normalized = IdentifierRules.Normalize(rawWorkerId, out var problem);

        if (normalized is not null)
        {
            return normalized;
        }

        refusal = problem switch
        {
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
            var other => throw new InvalidOperationException($"Unhandled identifier problem {other}."),
        };

        return null;
    }

    /// <summary>
    /// Refuses a capability the stored <c>text[]</c> cannot hold. Blank is meaningless rather than
    /// harmful; a control character is a <c>22021</c> the insert would surface as a <c>500</c>; an
    /// over-long name is a <c>22001</c> — all refused at the edge with a stable reason. SPEC §16.3.
    /// </summary>
    private static IResult? ValidateCapabilities(IReadOnlyList<string> capabilities)
    {
        foreach (var capability in capabilities)
        {
            if (IdentifierRules.Normalize(capability, out var problem) is not null)
            {
                continue;
            }

            return problem switch
            {
                IdentifierProblem.Missing => Problem(
                    "A capability name must be non-blank; omit the list to advertise nothing.",
                    WorkerErrorCode.InvalidRequest,
                    StatusCodes.Status400BadRequest),
                IdentifierProblem.ControlCharacter => Problem(
                    "A capability name must not contain control characters.",
                    WorkerErrorCode.InvalidCharacter,
                    StatusCodes.Status400BadRequest),
                IdentifierProblem.TooLong => Problem(
                    $"A capability name must be at most {Persistence.ControlPlaneDbContext.MaxIdentifierLength} characters.",
                    WorkerErrorCode.FieldTooLong,
                    StatusCodes.Status400BadRequest),
                var other => throw new InvalidOperationException($"Unhandled identifier problem {other}."),
            };
        }

        return null;
    }

    private static IResult Problem(string detail, WorkerErrorCode code, int statusCode) =>
        Results.Problem(
            title: "Worker request refused",
            detail: detail,
            statusCode: statusCode,
            extensions: new Dictionary<string, object?> { ["reason"] = code.ToString() });
}
