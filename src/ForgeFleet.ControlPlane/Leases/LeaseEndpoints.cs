using System.Security.Claims;
using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.ControlPlane.Workers;
using Microsoft.AspNetCore.Mvc;

namespace ForgeFleet.ControlPlane.Leases;

/// <summary>
/// The worker's lease surface: claim one run, renew it, and give it up. This is the smallest thing
/// that makes <c>Pending → Starting</c> reachable, and it deliberately does nothing with the lease
/// it grants — no namespace, no Job, no container. SPEC §11.3.
/// </summary>
/// <remarks>
/// Worker identity is the Development JWT's subject (ADR-0003); a production worker identity and the
/// mutual-TLS control channel of SPEC §6.2 path 3 are not implemented. The path's worker id must
/// still match the token's subject, so one authenticated worker cannot claim, renew, or release in
/// another's name — the fence would then be enforced against the wrong party.
/// </remarks>
public static class LeaseEndpoints
{
    public static IEndpointRouteBuilder MapLeaseEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/v1/workers/{workerId}/leases", ClaimAsync);
        endpoints.MapPost("/v1/workers/{workerId}/leases/{leaseId}/heartbeat", HeartbeatAsync);
        endpoints.MapDelete("/v1/workers/{workerId}/leases/{leaseId}", ReleaseAsync);
        return endpoints;
    }

    /// <summary>
    /// <c>201</c> with the granted lease, or <c>204</c> when there is nothing to claim so a polling
    /// worker is not handed an error for an empty queue. SPEC §11.3.
    /// </summary>
    /// <remarks>
    /// A worker the platform cannot vouch for is refused before the queue is even read: unknown,
    /// draining, unready, or past the heartbeat timeout is <c>409</c>, never a silently served lease.
    /// That is the fail-closed rule of SPEC §19 — no new work to a worker the platform cannot vouch
    /// for (ADR-0025). The readiness read and the claim are not one transaction; a worker that
    /// deregisters between them loses a lease it can simply release, which is the harmless direction.
    /// </remarks>
    private static async Task<IResult> ClaimAsync(
        string workerId,
        ClaimsPrincipal user,
        ILeaseStore store,
        IWorkerStore workers,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        // Canonical, so the id the readiness read and the claim use is the same string the worker
        // registered (and heartbeat, and may deregister) under. A padded id is a diagnosable 400 here
        // rather than a 409 that looks like the worker was never registered. SPEC §9.1, ADR-0025.
        if (WorkerIdentity.AuthorizeCanonical(user, workerId, out var authorizedWorkerId) is { } refusal)
        {
            return refusal;
        }

        var now = timeProvider.GetUtcNow();
        var readiness = await workers.ReadinessAsync(authorizedWorkerId, now, cancellationToken);
        if (readiness is not WorkerReadiness.Ready)
        {
            return NotReady(authorizedWorkerId, readiness);
        }

        var claim = await store.ClaimAsync(authorizedWorkerId, now, cancellationToken);

        return claim switch
        {
            LeaseClaim.Granted granted => TypedResults.Created(
                $"/v1/workers/{workerId}/leases/{granted.Lease.LeaseId}",
                LeaseResponse.FromDomain(granted)),
            LeaseClaim.GatewayFailure failure => Results.Problem(
                title: "Attempt credential unavailable",
                detail: failure.Detail,
                statusCode: StatusCodes.Status503ServiceUnavailable,
                extensions: new Dictionary<string, object?> { ["reason"] = "CredentialMintFailed" }),
            LeaseClaim.NothingAvailable => Results.NoContent(),
            _ => throw new InvalidOperationException($"Unhandled claim result {claim.GetType().Name}."),
        };
    }

    /// <summary>
    /// <c>200</c> with the renewed lease. A different worker, a stale epoch, or a lapsed lease is
    /// <c>409</c> and extends nothing, so a partitioned worker cannot keep a run it no longer owns.
    /// SPEC §11.3.
    /// </summary>
    private static async Task<IResult> HeartbeatAsync(
        string workerId,
        string leaseId,
        HeartbeatRequest? request,
        ClaimsPrincipal user,
        ILeaseStore store,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        if (WorkerIdentity.Authorize(user, workerId) is { } refusal)
        {
            return refusal;
        }

        if (request?.UnknownFields is { Count: > 0 } unknown)
        {
            // The epoch is the fence; a client that misspells it must not have its beat accepted
            // against a default. SPEC §16.3.
            return Invalid($"Unsupported heartbeat field(s): {string.Join(", ", unknown.Keys)}.");
        }

        if (request is null)
        {
            return Invalid("A heartbeat body carrying 'leaseEpoch' is required.");
        }

        var result = await store.HeartbeatAsync(
            workerId,
            leaseId,
            request.LeaseEpoch,
            timeProvider.GetUtcNow(),
            cancellationToken);

        return result.Fence switch
        {
            LeaseFence.Accepted when result.TryGetRenewed(out var renewed) => Results.Ok(LeaseResponse.FromDomain(renewed)),
            LeaseFence.WrongWorker => Refused(leaseId, LeaseFence.WrongWorker),
            LeaseFence.StaleEpoch => Refused(leaseId, LeaseFence.StaleEpoch),
            LeaseFence.Lapsed => Refused(leaseId, LeaseFence.Lapsed),
            var fence => throw new InvalidOperationException($"Unhandled fence {fence}."),
        };
    }

    /// <summary>
    /// <c>204</c> once the lease is ended. Releasing twice is not an error: a worker shutting down
    /// cannot know whether its last heartbeat or another release already ended it. SPEC §11.3, LC-09.
    /// </summary>
    private static async Task<IResult> ReleaseAsync(
        string workerId,
        string leaseId,
        [FromQuery] long? leaseEpoch,
        ClaimsPrincipal user,
        ILeaseStore store,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        if (WorkerIdentity.Authorize(user, workerId) is { } refusal)
        {
            return refusal;
        }

        // The epoch travels in the query string because a release has no other body to carry it and
        // an omitted fence must be refused rather than defaulted to zero. SPEC §11.3.
        if (leaseEpoch is null)
        {
            return Invalid("A release must present the lease epoch it holds as the 'leaseEpoch' query parameter.");
        }

        var result = await store.ReleaseAsync(
            workerId,
            leaseId,
            leaseEpoch.Value,
            timeProvider.GetUtcNow(),
            cancellationToken);

        return result.Outcome switch
        {
            LeaseReleaseOutcome.Released or LeaseReleaseOutcome.AlreadyEnded => Results.NoContent(),
            LeaseReleaseOutcome.LeaseNotFound => Results.Problem(
                title: "Lease not found",
                detail: $"No lease '{leaseId}' exists.",
                statusCode: StatusCodes.Status404NotFound,
                extensions: Reason(nameof(LeaseReleaseOutcome.LeaseNotFound))),
            LeaseReleaseOutcome.WrongWorker => Refused(leaseId, LeaseFence.WrongWorker),
            LeaseReleaseOutcome.StaleEpoch => Refused(leaseId, LeaseFence.StaleEpoch),
            var outcome => throw new InvalidOperationException($"Unhandled release outcome {outcome}."),
        };
    }

    /// <summary>
    /// <c>409</c> for a beat or release the fence refuses. The <c>reason</c> extension carries the
    /// fencing verdict so a worker can tell "I was superseded" from "I lost my lease to time".
    /// SPEC §11.3.
    /// </summary>
    private static IResult Refused(string leaseId, LeaseFence fence) =>
        Results.Problem(
            title: "Lease refused",
            detail: fence switch
            {
                LeaseFence.WrongWorker => $"Lease '{leaseId}' is held by another worker.",
                LeaseFence.StaleEpoch => $"The presented epoch is not the current fencing epoch of lease '{leaseId}'; a later holder has superseded this worker.",
                LeaseFence.Lapsed => $"Lease '{leaseId}' has lapsed or ended and cannot be renewed.",
                _ => throw new InvalidOperationException($"Unhandled fence {fence}."),
            },
            statusCode: StatusCodes.Status409Conflict,
            extensions: Reason(fence.ToString()));

    /// <summary>
    /// <c>409</c> for a worker that may not be offered work. The <c>reason</c> extension carries the
    /// stable code the worker branches on, and <c>readiness</c> names the specific verdict so "I am
    /// draining" is distinguishable from "my heartbeat lapsed". SPEC §19, ADR-0025.
    /// </summary>
    private static IResult NotReady(string workerId, WorkerReadiness readiness)
    {
        var code = readiness is WorkerReadiness.NotRegistered
            ? WorkerErrorCode.WorkerNotRegistered
            : WorkerErrorCode.WorkerNotReady;

        return Results.Problem(
            title: "Worker not ready for work",
            detail: readiness switch
            {
                WorkerReadiness.NotRegistered => $"Worker '{workerId}' is not registered; register before claiming work.",
                WorkerReadiness.Draining => $"Worker '{workerId}' is draining and takes no new work.",
                WorkerReadiness.Unready => $"Worker '{workerId}' is marked unready by the platform and takes no new work.",
                WorkerReadiness.HeartbeatExpired => $"Worker '{workerId}' has missed its heartbeat timeout and takes no new work.",
                WorkerReadiness.Ready => throw new InvalidOperationException("Ready is not a refusal."),
                _ => throw new InvalidOperationException($"Unhandled readiness {readiness}."),
            },
            statusCode: StatusCodes.Status409Conflict,
            extensions: new Dictionary<string, object?>
            {
                ["reason"] = code.ToString(),
                ["readiness"] = readiness.ToString(),
            });
    }

    private static Dictionary<string, object?> Reason(string reason) => new() { ["reason"] = reason };

    private static IResult Invalid(string detail) =>
        Results.Problem(title: "Invalid lease request", detail: detail, statusCode: StatusCodes.Status400BadRequest);
}
