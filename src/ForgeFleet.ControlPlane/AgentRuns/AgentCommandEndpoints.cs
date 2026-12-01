using System.Security.Claims;
using ForgeFleet.Contracts.Lifecycle;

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
        endpoints.MapPost("/v1/agent-runs/{runId}/commands", SubmitCommandAsync);
        return endpoints;
    }

    private static async Task<IResult> SubmitCommandAsync(
        string runId,
        SubmitCommandRequest? request,
        ClaimsPrincipal user,
        IAgentRunStore store,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        // The actor comes from the authenticated identity, never from the body. Refusing
        // anonymous callers keeps command authority tied to validated authentication. SPEC §9.1.
        if (ActorIdOf(user) is not { } actorId)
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

        if (request.UnknownFields is { Count: > 0 } unknown)
        {
            // Silently dropping these would let a client believe it set its own actor, command id,
            // or sequence. SPEC §9.1.
            return Invalid($"Unsupported command field(s): {string.Join(", ", unknown.Keys)}.");
        }

        if (request.Type is not { } type)
        {
            return Invalid("A command 'type' is required.");
        }

        if (string.IsNullOrWhiteSpace(request.IdempotencyKey))
        {
            return Invalid("An 'idempotencyKey' is required; a retry without one cannot be recognized. SPEC §16.4.");
        }

        var now = timeProvider.GetUtcNow();
        var command = new AgentCommand
        {
            // Server-assigned, never client-supplied. SPEC §9.1.
            CommandId = $"cmd-{Guid.NewGuid():n}",
            RunId = runId,
            Sequence = 0,
            ActorId = actorId,
            IdempotencyKey = request.IdempotencyKey.Trim(),
            Type = type,
            ExpectedRunVersion = request.ExpectedRunVersion,
            Mode = request.Mode,
            Message = request.Message,
            GracePeriod = request.GracePeriodSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : null,
            FinalizationActions = request.Actions ?? [],
            CreatedAt = now,
            ExpiresAt = now + (request.ExpiresInSeconds is { } lifetime
                ? TimeSpan.FromSeconds(lifetime)
                : DefaultCommandLifetime),
        };

        var submission = await store.SubmitAsync(command, now, cancellationToken);

        return submission switch
        {
            { Status: CommandSubmissionStatus.RunNotFound } => Results.Problem(
                title: "Run not found",
                detail: $"No agent run '{runId}' is visible to this caller.",
                statusCode: StatusCodes.Status404NotFound),
            { Acceptance: { } acceptance } => MapAcceptance(acceptance),
            { Status: var status } => throw new InvalidOperationException($"Unhandled submission status {status}."),
        };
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
            "This build does not implement the command. ExtendBudget needs budget validation that the Gateway does not provide yet. SPEC §16.9.",
        _ => "The command was refused.",
    };

    private static IResult Invalid(string detail) =>
        Results.Problem(title: "Invalid command", detail: detail, statusCode: StatusCodes.Status400BadRequest);

    /// <summary>
    /// The authenticated caller's identity, or <see langword="null"/> when there is none. Taken
    /// from the token, not from anything the client wrote in the request body. SPEC §9.1.
    /// </summary>
    private static string? ActorIdOf(ClaimsPrincipal user) =>
        user.Identity is { IsAuthenticated: true }
            ? user.FindFirstValue(ClaimTypes.NameIdentifier) ?? user.FindFirstValue("sub") ?? user.Identity.Name
            : null;
}

/// <summary>
/// The 202 body from SPEC §12.3. <see cref="Status"/> is <c>Accepted</c>, which means only that
/// the command was recorded and will be delivered — not that the agent acted on it.
/// </summary>
public sealed record CommandAcceptedResponse(string CommandId, string RunId, string Status, long Sequence)
{
    public CommandAcceptedResponse(string commandId, string runId, long sequence)
        : this(commandId, runId, nameof(CommandDeliveryStatus.Accepted), sequence)
    {
    }
}
