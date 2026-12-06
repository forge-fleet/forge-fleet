using System.Security.Claims;
using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.ControlPlane.Projects;
using Microsoft.AspNetCore.Mvc;

namespace ForgeFleet.ControlPlane.Deliveries;

/// <summary>
/// The worker's command-delivery surface: long-poll for the commands on a leased run, report back
/// what happened to one, and inspect a command. This makes SPEC §16.4 steps 1–2 real — a command is
/// persisted, then delivered over an outbound authenticated pull — without acting on it: the worker
/// acknowledging is the correct output here. SPEC §16.4, §12.3.
/// </summary>
/// <remarks>
/// Every call is fenced by the lease the worker presents. A stale epoch is refused with <c>409</c>, so
/// a partition survivor cannot drain another worker's commands or report on them. The channel is the
/// Development bearer token (ADR-0003), not the mutual-TLS outbound channel SPEC §6.1 wants. ADR-0022.
/// </remarks>
public static class CommandDeliveryEndpoints
{
    /// <summary>The most commands one pull may return when the caller asks for a full batch.</summary>
    public static readonly int MaxBatchSize = 100;

    /// <summary>The batch size a worker gets when it does not ask for one.</summary>
    public static readonly int DefaultBatchSize = 20;

    public static IEndpointRouteBuilder MapCommandDeliveryEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/v1/agent-runs/{runId}/commands/{commandId}", InspectCommandAsync);
        endpoints.MapGet("/v1/workers/{workerId}/runs/{runId}/commands", PullAsync);
        endpoints.MapPost("/v1/workers/{workerId}/runs/{runId}/commands/{commandId}/acknowledgement", AcknowledgeAsync);
        return endpoints;
    }

    /// <summary>
    /// <c>200</c> with the next batch, or with an empty batch when there is nothing to deliver. An empty
    /// batch is a normal answer so the worker can long-poll without an error path. SPEC §16.4.
    /// </summary>
    /// <remarks>
    /// Suppresses S107 ("too many parameters"). The parameter list is the minimal-API binding contract:
    /// each value is bound from the path or the query and validated here, so collapsing them into one
    /// record would need <c>[AsParameters]</c> and hide which fields come from where — the very
    /// distinction the epoch and cursor checks depend on. SPEC §16.3.
    /// </remarks>
    [SuppressMessage(
        "Major Code Smell",
        "S107:Methods should not have too many parameters",
        Justification = "A minimal-API handler's parameters are its binding contract; each is bound from the path or query and validated in place.")]
    private static async Task<IResult> PullAsync(
        string workerId,
        long runId,
        [FromQuery] string? leaseId,
        [FromQuery] long? leaseEpoch,
        [FromQuery] long? afterSequence,
        [FromQuery] int? max,
        ClaimsPrincipal user,
        ICommandDeliveryStore store,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        if (WorkerIdentity.Authorize(user, workerId) is { } refusal)
        {
            return refusal;
        }

        // The lease, its epoch, and the cursor are each required. Defaulting the epoch to zero would
        // accept a call that never presented the fence, and defaulting the cursor would silently replay
        // the stream from the start. SPEC §16.3, §11.3.
        if (string.IsNullOrWhiteSpace(leaseId))
        {
            return Invalid("A pull must present the 'leaseId' it holds.");
        }

        if (leaseEpoch is null)
        {
            return Invalid("A pull must present the 'leaseEpoch' it holds as a query parameter.");
        }

        if (afterSequence is null)
        {
            return Invalid("A pull must present 'afterSequence', the last sequence it finished with; use 0 for the start.");
        }

        if (max is <= 0)
        {
            return Invalid("'max' must be positive when supplied.");
        }

        var request = new CommandPullRequest(
            runId,
            workerId,
            leaseId,
            leaseEpoch.Value,
            afterSequence.Value,
            Math.Clamp(max ?? DefaultBatchSize, 1, MaxBatchSize));

        CommandPullResult result;
        try
        {
            result = await store.PullAsync(request, timeProvider.GetUtcNow(), cancellationToken);
        }
        catch (LifecycleGatewayUnavailableException ex)
        {
            return Results.Problem(
                title: "Finalization credential unavailable",
                detail: ex.Message,
                statusCode: StatusCodes.Status503ServiceUnavailable,
                extensions: new Dictionary<string, object?> { ["reason"] = "CredentialOperationFailed" });
        }

        return result switch
        {
            CommandPullResult.Pulled pulled => Results.Ok(new CommandBatchResponse(
                runId,
                pulled.Batch.NextSequence,
                pulled.Batch.HasMore,
                [.. pulled.Batch.Commands.Select(CommandDeliveryResponse.FromPulled)])),
            CommandPullResult.Refused refused => Fenced(refused.Fence),
            var other => throw new InvalidOperationException($"Unhandled pull result {other.GetType().Name}."),
        };
    }

    /// <summary>
    /// <c>200</c> with the delivery as it now stands. The store advances it only along the
    /// <see cref="CommandDelivery"/> table; a move it refuses is a <c>409</c> carrying the current
    /// status, not a silent no-op the caller cannot distinguish from success. SPEC §16.4.
    /// </summary>
    /// <remarks>
    /// Suppresses S107 for the same reason as <see cref="PullAsync"/>: the parameters are bound from the
    /// path and the body by the minimal-API pipeline, so they are not a call-site signature to shrink.
    /// </remarks>
    [SuppressMessage(
        "Major Code Smell",
        "S107:Methods should not have too many parameters",
        Justification = "A minimal-API handler's parameters are its binding contract; each is bound from the path or body and validated in place.")]
    private static async Task<IResult> AcknowledgeAsync(
        string workerId,
        long runId,
        string commandId,
        CommandAcknowledgementRequest? request,
        ClaimsPrincipal user,
        ICommandDeliveryStore store,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        if (WorkerIdentity.Authorize(user, workerId) is { } refusal)
        {
            return refusal;
        }

        if (request is null)
        {
            return Invalid("An acknowledgement body is required.");
        }

        if (request.UnknownFields is { Count: > 0 } unknown)
        {
            return Invalid($"Unsupported acknowledgement field(s): {string.Join(", ", unknown.Keys)}.");
        }

        if (string.IsNullOrWhiteSpace(request.LeaseId))
        {
            return Invalid("An acknowledgement must present the 'leaseId' the command was delivered on.");
        }

        if (request.Status is not { } status)
        {
            return Invalid("An acknowledgement must present a 'status' of 'Acknowledged', 'Applied', or 'Failed'.");
        }

        // A report may only name the statuses a worker reaches after receiving a command. Accepting
        // 'Delivered' or 'Accepted' here would let a worker invent a hand-over that never happened.
        if (status is not (CommandDeliveryStatus.Acknowledged
            or CommandDeliveryStatus.Applied
            or CommandDeliveryStatus.Failed))
        {
            return Invalid(
                $"'{status}' is not a status a worker reports. Report 'Acknowledged', 'Applied', or 'Failed'. SPEC §16.4.");
        }

        var result = await store.AcknowledgeAsync(
            workerId,
            runId,
            commandId,
            request,
            timeProvider.GetUtcNow(),
            cancellationToken);

        return result.Outcome switch
        {
            CommandAcknowledgementOutcome.Recorded when result.TryGetRecorded(out var recorded) =>
                Results.Ok(CommandDeliveryResponse.FromResult(recorded)),
            CommandAcknowledgementOutcome.RunNotFound => Results.Problem(
                title: "Run not found",
                detail: $"No agent run '{runId}' exists.",
                statusCode: StatusCodes.Status404NotFound,
                extensions: Reason(CommandDeliveryErrorCode.RunNotFound)),
            CommandAcknowledgementOutcome.CommandNotFound => Results.Problem(
                title: "Command not found",
                detail: $"No command '{commandId}' exists on run '{runId}'.",
                statusCode: StatusCodes.Status404NotFound,
                extensions: Reason(CommandDeliveryErrorCode.CommandNotFound)),
            CommandAcknowledgementOutcome.Refused when result.TryGetFence(out var fence) => Fenced(fence),
            CommandAcknowledgementOutcome.NotDelivered => Results.Problem(
                title: "Command not delivered",
                detail: $"Lease '{request.LeaseId}' has not been handed command '{commandId}', so there is nothing to acknowledge. SPEC §16.4.",
                statusCode: StatusCodes.Status409Conflict,
                extensions: Reason(CommandDeliveryErrorCode.CommandNotDelivered)),
            CommandAcknowledgementOutcome.NotAllowed => Results.Problem(
                title: "Delivery status not allowed",
                detail: $"The command is '{result.Delivery?.Status}'; the delivery table does not allow that transition. SPEC §16.4.",
                statusCode: StatusCodes.Status409Conflict,
                extensions: Reason(CommandDeliveryErrorCode.DeliveryStatusNotAllowed, result.Delivery?.Status)),
            var outcome => throw new InvalidOperationException($"Unhandled acknowledgement outcome {outcome}."),
        };
    }

    /// <summary>
    /// <c>200</c> with the command and its delivery status, or <c>404</c> for an unknown command. This is
    /// the endpoint SPEC §12.3 lists and this build answered <c>501</c> for. Reading does not advance
    /// delivery. SPEC §12.3.
    /// </summary>
    private static async Task<IResult> InspectCommandAsync(
        long runId,
        string commandId,
        ClaimsPrincipal user,
        ICommandDeliveryStore store,
        IProjectStore projects,
        CancellationToken cancellationToken)
    {
        // Inspection is authorized like the rest of the operator surface: an anonymous caller learns
        // nothing about runs or their commands. SPEC §9.1, ADR-0003.
        if (OperatorIdentity.ActorIdOf(user) is null)
        {
            return Results.Problem(
                title: "Authentication required",
                detail: "Command inspection needs an authenticated operator identity. Authentication is not configured yet (ADR-0003).",
                statusCode: StatusCodes.Status401Unauthorized);
        }

        // A caller whose token names no project it owns has nothing to inspect. SPEC §9.1, ADR-0030.
        var resolution = await ProjectIdentity.ResolveAsync(user, projects, cancellationToken);
        if (resolution is not ProjectResolution.Resolved project)
        {
            return resolution switch
            {
                ProjectResolution.Refused refused => refused.Refusal,
                _ => throw new InvalidOperationException($"Unhandled project resolution {resolution.GetType().Name}."),
            };
        }

        var inspection = await store.FindCommandAsync(runId, project.ProjectId, commandId, cancellationToken);

        return inspection is null
            ? Results.Problem(
                title: "Command not found",
                detail: $"No command '{commandId}' exists on run '{runId}'.",
                statusCode: StatusCodes.Status404NotFound,
                extensions: Reason(CommandDeliveryErrorCode.CommandNotFound))
            : Results.Ok(CommandInspectionResponse.FromInspection(inspection));
    }

    /// <summary>
    /// <c>409</c> for a call the lease fence refuses. The <c>reason</c> extension carries the fence so a
    /// worker can tell "I was superseded" from "my lease lapsed". SPEC §11.3.
    /// </summary>
    private static IResult Fenced(LeaseFence fence) =>
        Results.Problem(
            title: "Lease refused",
            detail: fence switch
            {
                LeaseFence.WrongWorker => "The lease is held by another worker, so its commands are not this worker's to read or report.",
                LeaseFence.StaleEpoch => "The presented epoch is not the run's current fencing epoch; a later holder has superseded this worker.",
                LeaseFence.Lapsed => "The lease has lapsed or ended and cannot carry command delivery.",
                _ => throw new InvalidOperationException($"Unhandled fence {fence}."),
            },
            statusCode: StatusCodes.Status409Conflict,
            extensions: Reason(CommandDeliveryErrorCode.LeaseRefused, fence));

    /// <summary>
    /// A <c>reason</c> extension and, when there is one, an extra field naming the specific verdict. The
    /// extra field is not called <c>detail</c>: that is a reserved member of a problem response, and a
    /// second one would collide with the prose above it.
    /// </summary>
    private static Dictionary<string, object?> Reason(CommandDeliveryErrorCode code, object? extra = null)
    {
        var extensions = new Dictionary<string, object?> { ["reason"] = code.ToString() };

        if (extra is null)
        {
            return extensions;
        }

        var (name, value) = extra switch
        {
            LeaseFence fence => ("fence", fence.ToString()),
            CommandDeliveryStatus status => ("deliveryStatus", status.ToString()),
            _ => throw new InvalidOperationException($"Unhandled problem detail {extra.GetType().Name}."),
        };

        extensions[name] = value;
        return extensions;
    }

    private static IResult Invalid(string detail) =>
        Results.Problem(title: "Invalid command delivery request", detail: detail, statusCode: StatusCodes.Status400BadRequest);
}
