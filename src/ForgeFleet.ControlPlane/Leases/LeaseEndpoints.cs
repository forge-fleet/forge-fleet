using System.Security.Claims;
using ForgeFleet.Contracts.Lifecycle;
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
    private static async Task<IResult> ClaimAsync(
        string workerId,
        ClaimsPrincipal user,
        ILeaseStore store,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        if (Authorize(user, workerId) is { } refusal)
        {
            return refusal;
        }

        var claim = await store.ClaimAsync(workerId, timeProvider.GetUtcNow(), cancellationToken);

        return claim switch
        {
            LeaseClaim.Granted granted => TypedResults.Created(
                $"/v1/workers/{workerId}/leases/{granted.Lease.LeaseId}",
                LeaseResponse.FromDomain(granted.Lease)),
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
        if (Authorize(user, workerId) is { } refusal)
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
            LeaseFence.Accepted => Results.Ok(LeaseResponse.FromDomain(result.Lease!)),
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
        if (Authorize(user, workerId) is { } refusal)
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
    /// The caller must be authenticated and must be the worker it names. A mismatch is <c>403</c>
    /// rather than a silent substitution: acting under another worker's name would put the fence on
    /// the wrong party. SPEC §9.1, ADR-0003.
    /// </summary>
    private static IResult? Authorize(ClaimsPrincipal user, string workerId)
    {
        if (OperatorIdentity.ActorIdOf(user) is not { } caller)
        {
            return Results.Problem(
                title: "Authentication required",
                detail: "A worker lease call needs an authenticated worker identity. Authentication is not configured yet (ADR-0003).",
                statusCode: StatusCodes.Status401Unauthorized);
        }

        if (!string.Equals(caller, workerId, StringComparison.Ordinal))
        {
            return Results.Problem(
                title: "Worker identity mismatch",
                detail: "A worker may only claim, renew, or release leases under its own identity.",
                statusCode: StatusCodes.Status403Forbidden);
        }

        return null;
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

    private static Dictionary<string, object?> Reason(string reason) => new() { ["reason"] = reason };

    private static IResult Invalid(string detail) =>
        Results.Problem(title: "Invalid lease request", detail: detail, statusCode: StatusCodes.Status400BadRequest);
}
