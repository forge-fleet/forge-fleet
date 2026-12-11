using System.Security.Claims;
using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.ControlPlane.Leases;

/// <summary>
/// The Supervisor's start report: "the runtime for this leased run is up". It is the only caller of
/// <c>Starting → Running</c>, so the transition is an observation the leaseholder reports rather than a lease
/// side effect. A run that never reports this cannot be left stuck — an expired lease requeues it — while a run
/// that did has left the only state a requeue is for. SPEC §11.2, §11.3.
/// </summary>
/// <remarks>
/// Identity is the Development JWT's subject and must equal the path's <c>workerId</c> (ADR-0003); the fence is
/// the lease epoch in the body, exactly as the delivery surface uses it.
/// </remarks>
public static class RunStartEndpoints
{
    public static IEndpointRouteBuilder MapRunStartEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/v1/workers/{workerId}/runs/{runId}/started", ReportStartedAsync);
        return endpoints;
    }

    /// <summary>
    /// <c>200</c> with the run's state, which is <c>Running</c> for a first report and the current state for a
    /// repeat. A fenced call is <c>409</c>: a report from a holder the platform no longer recognizes must be
    /// refused rather than applied. SPEC §11.3.
    /// </summary>
    private static async Task<IResult> ReportStartedAsync(
        string workerId,
        long runId,
        RunStartedRequest? request,
        ClaimsPrincipal user,
        IRunStartStore store,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        if (WorkerIdentity.Authorize(user, workerId) is { } refusal)
        {
            return refusal;
        }

        if (request?.UnknownFields is { Count: > 0 } unknown)
        {
            return RunReportResponses.Invalid(
                "Invalid start report",
                $"Unsupported start report field(s): {string.Join(", ", unknown.Keys)}.");
        }

        if (request?.LeaseId is null or <= 0)
        {
            return RunReportResponses.Invalid(
                "Invalid start report",
                "A start report must present the numeric 'leaseId' the run is held under.");
        }

        if (request.LeaseEpoch is not { } leaseEpoch)
        {
            return RunReportResponses.Invalid(
                "Invalid start report",
                "A start report must present the 'leaseEpoch' as a number.");
        }

        var result = await store.ReportRunningAsync(
            workerId,
            runId,
            request.LeaseId,
            leaseEpoch,
            timeProvider.GetUtcNow(),
            cancellationToken);

        return result switch
        {
            RunStartResult.Recorded recorded => Results.Ok(new { runId, state = recorded.State.ToString() }),
            RunStartResult.Refused refused => RunReportResponses.Refused(refused.Fence),
            RunStartResult.RunNotFound => Results.Problem(
                title: "Run not found",
                detail: $"No agent run '{runId}' exists.",
                statusCode: StatusCodes.Status404NotFound,
                extensions: RunReportResponses.Reason("RunNotFound")),
            RunStartResult.NotStartable notStartable => Results.Problem(
                title: "Run not startable",
                detail: $"Run '{runId}' is '{notStartable.State}' and a start report cannot apply to it.",
                statusCode: StatusCodes.Status409Conflict,
                extensions: RunReportResponses.Reason("RunNotStartable", notStartable.State.ToString())),
            var other => throw new InvalidOperationException($"Unhandled run start result {other.GetType().Name}."),
        };
    }
}
