using System.Security.Claims;
using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.ControlPlane.Workspaces;

/// <summary>
/// The workspace lifecycle surface the Worker reports through: record the namespace it created for a run,
/// and record each step of deleting it. The Worker holds the cluster authority and performs both; the
/// Control Plane records the fact so inspection, cleanup status, and the run's own history are the
/// platform's, not a Worker's claim taken on trust (SPEC §11.2, §16.8, LC-13).
/// </summary>
/// <remarks>
/// Identity is the Development JWT's subject and must equal the path's <c>workerId</c>, exactly as the lease
/// API requires (ADR-0003, ADR-0025). The fence is the run's current <c>LeaseEpoch</c>, presented in the
/// body: a Worker that was superseded cannot record a namespace or delete one under an epoch the run has
/// moved past (SPEC §11.3).
/// </remarks>
public static class WorkspaceEndpoints
{
    public static IEndpointRouteBuilder MapWorkspaceEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPut("/v1/workers/{workerId}/runs/{runId}/workspace", RecordAsync);
        endpoints.MapPut("/v1/workers/{workerId}/runs/{runId}/cleanup", ReportCleanupAsync);
        endpoints.MapGet("/v1/workers/{workerId}/cleanup", PendingCleanupAsync);
        return endpoints;
    }

    /// <summary>
    /// <c>200</c> once the namespace is recorded. Recording the same name twice is idempotent; a different
    /// name for a run that already has one is <c>409</c> so a retry converges instead of duplicating.
    /// </summary>
    private static async Task<IResult> RecordAsync(
        string workerId,
        long runId,
        RecordWorkspaceRequest? request,
        ClaimsPrincipal user,
        IWorkspaceStore store,
        CancellationToken cancellationToken)
    {
        if (WorkerIdentity.Authorize(user, workerId) is { } refusal)
        {
            return refusal;
        }

        if (request?.UnknownFields is { Count: > 0 } unknown)
        {
            return Problem(
                "Unsupported workspace field(s): " + string.Join(", ", unknown.Keys) + ".",
                WorkspaceErrorCode.InvalidRequest,
                StatusCodes.Status400BadRequest);
        }

        if (request?.LeaseEpoch is not { } leaseEpoch)
        {
            return Problem(
                "A workspace record must present the lease epoch it provisioned under as 'leaseEpoch'.",
                WorkspaceErrorCode.InvalidRequest,
                StatusCodes.Status400BadRequest);
        }

        if (IdentifierRules.Normalize(request?.WorkspaceId, out var problem) is not { } workspaceId)
        {
            return problem switch
            {
                IdentifierProblem.Missing => Problem(
                    "A workspace id is required.", WorkspaceErrorCode.InvalidRequest, StatusCodes.Status400BadRequest),
                IdentifierProblem.ControlCharacter => Problem(
                    "A workspace id must not contain control characters.", WorkspaceErrorCode.InvalidRequest, StatusCodes.Status400BadRequest),
                IdentifierProblem.TooLong => Problem(
                    $"A workspace id must be at most {Persistence.ControlPlaneDbContext.MaxIdentifierLength} characters.",
                    WorkspaceErrorCode.InvalidRequest,
                    StatusCodes.Status400BadRequest),
                var other => throw new InvalidOperationException($"Unhandled identifier problem {other}."),
            };
        }

        var result = await store.RecordAsync(
            runId,
            workspaceId,
            leaseEpoch,
            cancellationToken);

        return result switch
        {
            RecordWorkspaceResult.Recorded => Results.NoContent(),
            RecordWorkspaceResult.Conflict conflict => Problem(
                $"Run '{runId}' already has workspace '{conflict.RecordedWorkspaceId}'; a second name is refused rather than replacing it.",
                WorkspaceErrorCode.WorkspaceConflict,
                StatusCodes.Status409Conflict),
            RecordWorkspaceResult.Fenced => Problem(
                $"The presented epoch is not the current fencing epoch of run '{runId}'.",
                WorkspaceErrorCode.Fenced,
                StatusCodes.Status409Conflict),
            RecordWorkspaceResult.RunNotFound => Problem(
                $"No agent run '{runId}' exists.",
                WorkspaceErrorCode.RunNotFound,
                StatusCodes.Status404NotFound),
            var other => throw new InvalidOperationException($"Unhandled workspace record result {other.GetType().Name}."),
        };
    }

    /// <summary>
    /// <c>200</c> with the cleanup status now stored. The step is applied only through
    /// <c>CleanupTransitions</c>, so a Worker that reports <c>Succeeded</c> without <c>InProgress</c>, or on a
    /// run that never finished, is refused rather than allowed to skip a step (SPEC §11.2, LC-13).
    /// </summary>
    private static async Task<IResult> ReportCleanupAsync(
        string workerId,
        long runId,
        ReportCleanupRequest? request,
        ClaimsPrincipal user,
        IWorkspaceStore store,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        if (WorkerIdentity.Authorize(user, workerId) is { } refusal)
        {
            return refusal;
        }

        if (request?.UnknownFields is { Count: > 0 } unknown)
        {
            return Problem(
                "Unsupported cleanup field(s): " + string.Join(", ", unknown.Keys) + ".",
                WorkspaceErrorCode.InvalidRequest,
                StatusCodes.Status400BadRequest);
        }

        if (request?.LeaseEpoch is not { } leaseEpoch)
        {
            return Problem(
                "A cleanup report must present the lease epoch it acts under as 'leaseEpoch'.",
                WorkspaceErrorCode.InvalidRequest,
                StatusCodes.Status400BadRequest);
        }

        if (!Enum.TryParse<CleanupStatus>(request.Status, ignoreCase: false, out var status)
            || status is CleanupStatus.Pending)
        {
            // Pending is a run's initial value, not a step a Worker reports; accepting it would let a
            // failed reclaim be reset to "not started". SPEC §16.3.
            return Problem(
                "A cleanup report status must be 'InProgress', 'Succeeded', or 'Failed'.",
                WorkspaceErrorCode.InvalidRequest,
                StatusCodes.Status400BadRequest);
        }

        var result = await store.ReportCleanupAsync(
            runId,
            status,
            leaseEpoch,
            request.Detail,
            timeProvider.GetUtcNow(),
            cancellationToken);

        return result switch
        {
            ReportCleanupResult.Recorded recorded => Results.Ok(new { runId, cleanupStatus = recorded.Status.ToString() }),
            ReportCleanupResult.TransitionRefused refused => Problem(
                $"Run '{runId}' is '{refused.Status}'; cleanup may not move to '{status}' from there.",
                WorkspaceErrorCode.CleanupTransitionRefused,
                StatusCodes.Status409Conflict),
            ReportCleanupResult.Fenced => Problem(
                $"The presented epoch is not the current fencing epoch of run '{runId}'.",
                WorkspaceErrorCode.Fenced,
                StatusCodes.Status409Conflict),
            ReportCleanupResult.RunNotFound => Problem(
                $"No agent run '{runId}' exists.",
                WorkspaceErrorCode.RunNotFound,
                StatusCodes.Status404NotFound),
            ReportCleanupResult.NotFinished => Problem(
                $"Run '{runId}' is not Finished; its namespace is not reclaimed until it is.",
                WorkspaceErrorCode.RunNotFinished,
                StatusCodes.Status409Conflict),
            ReportCleanupResult.NoWorkspace => Problem(
                $"Run '{runId}' has no recorded workspace; there is nothing to reclaim.",
                WorkspaceErrorCode.NoWorkspace,
                StatusCodes.Status409Conflict),
            var other => throw new InvalidOperationException($"Unhandled cleanup report result {other.GetType().Name}."),
        };
    }

    /// <summary>
    /// The finished, provisioned runs whose namespace this Worker still has to delete, oldest first. A
    /// Worker that was offline drains the backlog over several passes, and a run already deleted drops out
    /// because its status is <c>Succeeded</c>. SPEC §11.2, LC-13.
    /// </summary>
    private static async Task<IResult> PendingCleanupAsync(
        string workerId,
        [Microsoft.AspNetCore.Mvc.FromQuery] int? max,
        ClaimsPrincipal user,
        IWorkspaceStore store,
        CancellationToken cancellationToken)
    {
        if (WorkerIdentity.Authorize(user, workerId) is { } refusal)
        {
            return refusal;
        }

        // Bounded so one Worker does not try to delete an unbounded backlog in a single pass, and a
        // non-positive value takes the default rather than returning an empty page that looks caught up.
        var limit = max is > 0 ? max.Value : 50;
        var candidates = await store.PendingCleanupAsync(limit, cancellationToken);

        return Results.Ok(new { runs = candidates });
    }

    private static IResult Problem(string detail, WorkspaceErrorCode code, int statusCode) =>
        Results.Problem(
            title: "Workspace request refused",
            detail: detail,
            statusCode: statusCode,
            extensions: new Dictionary<string, object?> { ["reason"] = code.ToString() });
}
