using System.Diagnostics;
using System.Security.Claims;
using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.ControlPlane.Audit;
using ForgeFleet.ControlPlane.Authorization;
using ForgeFleet.ControlPlane.Observability;
using ForgeFleet.ControlPlane.Projects;
using Microsoft.AspNetCore.Mvc;

namespace ForgeFleet.ControlPlane.AgentRuns;

/// <summary>
/// The run control surface from SPEC §12.3. Submitting a command is the only way to change a
/// run, and every submission reaches a decision through the Contracts applier rather than
/// re-deriving legality here. SPEC §9.1, §16.2.
/// </summary>
public static class AgentCommandEndpoints
{
    /// <summary>Deliverable window applied when the request does not set <c>expiresInSeconds</c>.</summary>
    public static readonly TimeSpan DefaultCommandLifetime = TimeSpan.FromMinutes(15);

    public static IEndpointRouteBuilder MapAgentRunCommandEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/v1/agent-runs/{runId}/commands", SubmitCommandAsync)
            .WithMetadata(RequireCommandCapabilityMetadata.Instance);
        return endpoints;
    }

    private static async Task<IResult> SubmitCommandAsync(
        long runId,
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
        SubmitCommandRequest? request,
        ClaimsPrincipal user,
        [FromServices] CommandSubmissionServices services,
        IAuthorizationAudit audit,
        HttpContext httpContext,
        CancellationToken cancellationToken)
    {
        // The actor comes from the authenticated identity, never from the body. Refusing anonymous
        // callers keeps command authority tied to validated authentication. SPEC §9.1.
        if (OperatorIdentity.ActorIdOf(user) is not { } actorId)
        {
            return Results.Problem(
                title: "Authentication required",
                detail: "Command submission needs an authenticated operator identity. Authentication is not configured yet (ADR-0003).",
                statusCode: StatusCodes.Status401Unauthorized);
        }

        if (request is null)
        {
            return Invalid("A command body is required.");
        }

        var body = ValidateBody(request);
        if (body is not CommandBody.Valid validated)
        {
            return body switch
            {
                CommandBody.Refused refused => refused.Refusal,
                _ => throw new InvalidOperationException($"Unhandled command body {body.GetType().Name}."),
            };
        }

        // The command's run must be in the caller's project: a Steer aimed at another project's run is
        // reported RunNotFound, not applied. This is the same boundary the read side uses. ADR-0030.
        var resolution = await ProjectIdentity.ResolveAsync(user, services.Projects, cancellationToken);
        if (resolution is not ProjectResolution.Resolved project)
        {
            return resolution switch
            {
                ProjectResolution.Refused refused => refused.Refusal,
                _ => throw new InvalidOperationException($"Unhandled project resolution {resolution.GetType().Name}."),
            };
        }

        if (ResolveIdempotencyKey(idempotencyKey, request.IdempotencyKey, out var resolvedKey) is { } keyRefusal)
        {
            return keyRefusal;
        }

        var now = services.TimeProvider.GetUtcNow();
        var command = new AgentCommand
        {
            // Database-assigned on insert, never client-supplied. SPEC §9.1.
            CommandId = 0,
            RunId = runId,
            Sequence = 0,
            ActorId = actorId,
            IdempotencyKey = resolvedKey,
            Type = validated.Type,
            ExpectedRunVersion = request.ExpectedRunVersion,
            Mode = request.Mode,
            Message = request.Message,
            GracePeriod = request.GracePeriodSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : null,
            FinalizationActions = request.Actions ?? [],
            BudgetExtension = validated.BudgetExtension,
            CreatedAt = now,
            ExpiresAt = now + (request.ExpiresInSeconds is { } lifetime
                ? TimeSpan.FromSeconds(lifetime)
                : DefaultCommandLifetime),
        };

        // The allowance the middleware stashed is handed to the store call that performs the mutation, so the
        // audit row commits with the command rather than in a second save after this handler returns. LC-08.
        var allowance = audit.ReadAllowance(httpContext);
        var submission = await services.Store.SubmitAsync(
            command,
            project.ProjectId,
            now,
            cancellationToken,
            allowance);

        // A submission's span names the run and the command it accepted, from the allowlist only.
        // SPEC §16.11.
        if (submission.Acceptance is { } acceptance)
        {
            ObservabilityActivity.AnnotateCommand(Activity.Current, acceptance.RunId, acceptance.CommandId);
        }

        return MapSubmission(runId, submission);
    }

    /// <summary>
    /// The body checks a submission needs before any store is touched: a known set of fields, a command
    /// type, a positive grace period, and the limits an <see cref="AgentCommandType.ExtendBudget"/>
    /// requires. Returns the values the command is built from, or the refusal to send. SPEC §9.1, §12.3,
    /// §16.2, §16.5.
    /// </summary>
    private static CommandBody ValidateBody(SubmitCommandRequest request)
    {
        if (request.UnknownFields is { Count: > 0 } unknown)
        {
            // Silently dropping these would let a client believe it set its own actor, command id,
            // or sequence. SPEC §9.1.
            return new CommandBody.Refused(
                Invalid($"Unsupported command field(s): {string.Join(", ", unknown.Keys)}."));
        }

        if (request.Type is not { } type)
        {
            return new CommandBody.Refused(Invalid("A command 'type' is required."));
        }

        // A grace period is a duration the server must be able to apply; a zero or negative one would make
        // the bounded finalization unbounded (or negative), and the pure contract rejects it deep inside the
        // store as an unhandled fault. Reject it here as the 400 it is, before anything is persisted.
        // SPEC §12.3, §16.3, §16.5.
        if (request.GracePeriodSeconds is <= 0)
        {
            return new CommandBody.Refused(
                Invalid("'gracePeriodSeconds' must be positive; omit it to use the server's default."));
        }

        return type == AgentCommandType.ExtendBudget ? ResolveBudgetExtension(request) : new CommandBody.Valid(type, null);
    }

    private static CommandBody ResolveBudgetExtension(SubmitCommandRequest request)
    {
        if (request.InputTokenLimit is not { } input
            || request.OutputTokenLimit is not { } output
            || request.RequestLimit is not { } requests
            || request.MaxConcurrentRequests is not { } concurrent)
        {
            return new CommandBody.Refused(
                Invalid("ExtendBudget requires inputTokenLimit, outputTokenLimit, requestLimit, and maxConcurrentRequests."));
        }

        return new CommandBody.Valid(
            AgentCommandType.ExtendBudget,
            new BudgetExtension(input, output, requests, concurrent));
    }

    /// <summary>The response for the store's answer, so the handler reads as validation, then one call. SPEC §12.3.</summary>
    private static IResult MapSubmission(long runId, CommandSubmission submission) => submission switch
    {
        { Status: CommandSubmissionStatus.RunNotFound } => Results.Problem(
            title: "Run not found",
            detail: $"No agent run '{runId}' is visible to this caller.",
            statusCode: StatusCodes.Status404NotFound),
        { Status: CommandSubmissionStatus.GatewayFailure } => Results.Problem(
            title: "Credential operation failed",
            detail: submission.GatewayDetail ?? "The LLM Gateway was unreachable while applying the command.",
            statusCode: StatusCodes.Status503ServiceUnavailable,
            extensions: new Dictionary<string, object?> { ["reason"] = "CredentialOperationFailed" }),
        { Acceptance: { } acceptance } => MapAcceptance(acceptance),
        { Status: var status } => throw new InvalidOperationException($"Unhandled submission status {status}."),
    };

    /// <summary>
    /// The idempotency key for a command, resolved from the two places a client may put it. The
    /// <c>Idempotency-Key</c> header SPEC §12.3 documents is authoritative; a body field is still
    /// accepted so an existing caller keeps working. When both are present they must name the same
    /// key: choosing one silently is the substitution SPEC §16.3 forbids, so a disagreement is a
    /// <c>400</c>. SPEC §12.3, §16.3, §16.4.
    /// </summary>
    /// <returns>The refusal to return, or <see langword="null"/> when <paramref name="key"/> is the key to store.</returns>
    private static IResult? ResolveIdempotencyKey(string? headerKey, string? bodyKey, out string key)
    {
        var header = headerKey?.Trim();
        var body = bodyKey?.Trim();

        if (!string.IsNullOrEmpty(header) && !string.IsNullOrEmpty(body)
            && header != body)
        {
            key = string.Empty;
            return Invalid(
                "The 'Idempotency-Key' header and the body's 'idempotencyKey' disagree; send one key or the same key in both. SPEC §12.3, §16.3.");
        }

        key = !string.IsNullOrEmpty(header) ? header : body ?? string.Empty;

        return string.IsNullOrEmpty(key)
            ? Invalid("An 'Idempotency-Key' header is required; a retry without one cannot be recognized. SPEC §16.4.")
            : null;
    }

    private static IResult MapAcceptance(CommandAcceptance acceptance) => acceptance.Result switch
    {
        CommandApplyResult.Applied => Results.Json(
            new CommandAcceptedResponse(acceptance.CommandId, acceptance.RunId, acceptance.Sequence),
            statusCode: StatusCodes.Status202Accepted),
        CommandApplyResult.Conflict conflict => Rejected(
            StatusCodes.Status409Conflict,
            "Command conflict",
            Describe(conflict.Reason),
            acceptance,
            conflict.Reason.ToString()),
        CommandApplyResult.Rejected rejection => Rejected(
            StatusCodes.Status422UnprocessableEntity,
            "Command rejected",
            Describe(rejection.Reason),
            acceptance,
            rejection.Reason.ToString()),
        _ => throw new InvalidOperationException($"Unhandled result {acceptance.Result}."),
    };

    private static IResult Rejected(
        int statusCode,
        string title,
        string detail,
        CommandAcceptance acceptance,
        string reason) =>
        Results.Problem(
            title: title,
            detail: detail,
            statusCode: statusCode,
            extensions: new Dictionary<string, object?>
            {
                ["commandId"] = acceptance.CommandId,
                ["runId"] = acceptance.RunId,
                ["sequence"] = acceptance.Sequence,
                ["reason"] = reason,
            });

    private static string Describe(CommandConflictReason reason) => reason switch
    {
        CommandConflictReason.VersionMismatch =>
            "The run moved since this command was written. Re-read the run and retry with the current version. SPEC §12.3.",
        CommandConflictReason.IllegalTransition =>
            "The state machine has no edge from the run's current state to the requested one. SPEC §11.2.",
        CommandConflictReason.IdempotencyKeyReuse =>
            "This command id or idempotency key was already used for a different instruction. SPEC §16.4.",
        _ => "The command conflicts with the run's current state.",
    };

    private static string Describe(CommandRejectionReason reason) => reason switch
    {
        CommandRejectionReason.Expired =>
            "The command expired before it could be applied. Submit a new command. SPEC §16.4.",
        CommandRejectionReason.NotAcceptableInCurrentState =>
            "The run's state does not accept this command. SPEC §9.1.",
        CommandRejectionReason.NotImplemented =>
            "This build does not have the Gateway capability required to apply this command.",
        CommandRejectionReason.BelowConsumedUsage =>
            "The requested limits are below consumed usage or outstanding reservations. Increase the limits and retry. SPEC §16.9.",
        CommandRejectionReason.InvalidBudgetExtension =>
            "Every requested budget limit must be positive.",
        _ => "The command was refused.",
    };

    private static IResult Invalid(string detail) =>
        Results.Problem(title: "Invalid command", detail: detail, statusCode: StatusCodes.Status400BadRequest);
}
