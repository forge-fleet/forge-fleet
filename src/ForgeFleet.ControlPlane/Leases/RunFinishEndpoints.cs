using System.Security.Claims;
using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.ControlPlane.Leases;

/// <summary>
/// The Supervisor's finish report: "the adapter's session for this leased run has ended, with this outcome". It is
/// the only caller of <c>Running → Finalizing → Finished</c>, so a completed run does not wait for its deadline to
/// be ended by the reconciler. The outcome is the Supervisor's claim; the state change is the platform's, which is
/// why a run in a state the platform already decided refuses the report rather than adopting it. SPEC §11.2,
/// §11.3, §11.4.
/// </summary>
/// <remarks>
/// Identity is the Development JWT's subject and must equal the path's <c>workerId</c> (ADR-0003); the fence is
/// the lease epoch in the body, exactly as the start report and the delivery surface use it.
/// </remarks>
public static class RunFinishEndpoints
{
    public static IEndpointRouteBuilder MapRunFinishEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/v1/workers/{workerId}/runs/{runId}/finished", ReportFinishedAsync);
        return endpoints;
    }

    /// <summary>
    /// <c>200</c> with the run's terminal state and outcome. A repeat of the report that finished the run is
    /// idempotent and appends no second event. A fenced call, or one for a run in a state from which a finish
    /// cannot come, is <c>409</c> and changes nothing. SPEC §11.2, §11.3, §11.4, ADR-0023.
    /// </summary>
    private static async Task<IResult> ReportFinishedAsync(
        string workerId,
        long runId,
        RunFinishedRequest? request,
        ClaimsPrincipal user,
        IRunFinishStore store,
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
                "Invalid finish report",
                $"Unsupported finish report field(s): {string.Join(", ", unknown.Keys)}.");
        }

        if (request?.LeaseId is null or <= 0)
        {
            return RunReportResponses.Invalid(
                "Invalid finish report",
                "A finish report must present the numeric 'leaseId' the run is held under.");
        }

        if (request.LeaseEpoch is not { } leaseEpoch)
        {
            return RunReportResponses.Invalid(
                "Invalid finish report",
                "A finish report must present the 'leaseEpoch' as a number.");
        }

        if (request.Outcome is not { } outcome)
        {
            return RunReportResponses.Invalid(
                "Invalid finish report",
                "A finish report must present an 'outcome' of 'Completed' or 'Failed'.");
        }

        if (outcome is not (AgentRunOutcome.Completed or AgentRunOutcome.Failed))
        {
            // The Supervisor maps the adapter's process result to exactly these two. A Kill, Cancel, deadline, or
            // budget outcome belongs to the platform and would rewrite a decision it already made. SPEC §11.2.
            return RunReportResponses.Invalid(
                "Invalid finish report",
                $"A finish report outcome must be 'Completed' or 'Failed', not '{outcome}'.");
        }

        var result = await store.ReportFinishedAsync(
            workerId,
            runId,
            request.LeaseId,
            leaseEpoch,
            outcome,
            timeProvider.GetUtcNow(),
            cancellationToken);

        return result switch
        {
            RunFinishResult.Recorded recorded => Results.Ok(new
            {
                runId,
                state = recorded.State.ToString(),
                outcome = recorded.Outcome.ToString(),
            }),
            RunFinishResult.Refused refused => RunReportResponses.Refused(refused.Fence),
            RunFinishResult.CredentialOperationFailed failed => Results.Problem(
                title: "Credential operation failed",
                detail: failed.Detail,
                statusCode: StatusCodes.Status503ServiceUnavailable,
                extensions: RunReportResponses.Reason("CredentialOperationFailed")),
            RunFinishResult.RunNotFound => Results.Problem(
                title: "Run not found",
                detail: $"No agent run '{runId}' exists.",
                statusCode: StatusCodes.Status404NotFound,
                extensions: RunReportResponses.Reason("RunNotFound")),
            RunFinishResult.NotFinishable notFinishable => Results.Problem(
                title: "Run not finishable",
                detail: $"Run '{runId}' is '{notFinishable.State}' and a finish report cannot apply to it.",
                statusCode: StatusCodes.Status409Conflict,
                extensions: RunReportResponses.Reason("RunNotFinishable", notFinishable.State.ToString())),
            var other => throw new InvalidOperationException($"Unhandled run finish result {other.GetType().Name}."),
        };
    }
}
