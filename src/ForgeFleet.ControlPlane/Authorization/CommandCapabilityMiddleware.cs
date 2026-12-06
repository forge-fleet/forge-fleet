using System.Globalization;
using System.Text.Json;
using ForgeFleet.Contracts.Audit;
using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.ControlPlane.AgentRuns;
using ForgeFleet.ControlPlane.Audit;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.Options;

namespace ForgeFleet.ControlPlane.Authorization;

/// <summary>
/// Refuses a command whose type the caller's token does not authorize, before the handler runs. The
/// decision is a named policy over <see cref="OperatorIdentity.HasCapability"/>, not an <c>if</c> in
/// the endpoint, because the next endpoint would have to remember to repeat it. A type the contract
/// cannot name and a type with no policy both fail closed. SPEC §9.1, §16.2, ADR-0031.
/// </summary>
/// <remarks>
/// A refusal is recorded here, in its own commit, because the handler it refuses never runs and so there
/// is no mutation to join (LC-08). An allow is only stashed on the request: the mutating handler commits
/// the audit row with its change, which is the one-transaction discipline ADR-0023 states for a decision
/// that has a change to join.
/// </remarks>
public sealed class CommandCapabilityMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(
        HttpContext context,
        IAuthorizationService authorization,
        ICommandCapabilityPolicy policy,
        IAuthorizationAudit audit,
        IOptions<JsonOptions> jsonOptions)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(authorization);
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(audit);
        ArgumentNullException.ThrowIfNull(jsonOptions);

        if (context.GetEndpoint()?.Metadata.GetMetadata<RequireCommandCapabilityMetadata>() is null)
        {
            await next(context);
            return;
        }

        if (OperatorIdentity.ActorIdOf(context.User) is not { } actorId)
        {
            await RefuseAsync(
                context,
                "Authentication required",
                "Command submission needs an authenticated operator identity. Authentication is not configured yet (ADR-0003).",
                StatusCodes.Status401Unauthorized);
            return;
        }

        var type = await ReadCommandTypeAsync(context.Request, jsonOptions.Value.SerializerOptions, context.RequestAborted);

        // A body that states no type is not an authorization answer: the endpoint returns its own 400
        // naming the missing field, rather than a capability the caller never needed. A malformed body
        // is the same: binding fails here exactly as it would there, so the endpoint answers the 400.
        if (type is null)
        {
            await next(context);
            return;
        }

        // An undefined enum value binds rather than throws, and has no policy, so it is refused here
        // rather than handed to the applier, where it would surface as a state rejection.
        if (policy.RequiredCapability(type.Value) is not { } capability)
        {
            await audit.RecordRefusalAsync(
                context.User,
                capability: null,
                AuditDecisionReason.CapabilityPolicyMissing,
                TargetOf(context),
                context.RequestAborted);
            await RefuseAsync(
                context,
                "Capability required",
                $"The command type '{type}' has no authorization policy, so it is refused rather than allowed by default. SPEC §9.1.",
                StatusCodes.Status403Forbidden,
                reason: "CapabilityPolicyMissing");
            return;
        }

        var decision = await authorization.AuthorizeAsync(context.User, resource: null, capability);
        if (!decision.Succeeded)
        {
            await audit.RecordRefusalAsync(
                context.User,
                capability,
                AuditRefusalReason.ForMissingCapability(capability),
                TargetOf(context),
                context.RequestAborted);
            await RefuseAsync(
                context,
                "Capability required",
                $"The command type '{type}' requires the '{capability}' capability, which this token does not carry. SPEC §9.1.",
                StatusCodes.Status403Forbidden,
                reason: "CapabilityRequired",
                capability);
            return;
        }

        // The verdict travels with the request, not on a singleton: a second concurrent request on the same
        // instance must not read this one's allowance. The handler commits the row with its mutation.
        audit.StageAllowance(context, new AuditAllowance(actorId, capability));

        await next(context);
    }

    /// <summary>
    /// The run a submission names, read from the route so a refusal about another project's run records
    /// its id — the one fact the refusal already revealed — and nothing else.
    /// </summary>
    private static AuditTarget TargetOf(HttpContext context) =>
        context.Request.RouteValues.TryGetValue("runId", out var value)
            && long.TryParse(
                value?.ToString(),
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out var runId)
            ? AuditTarget.ForRun(runId)
            : AuditTarget.None;

    private static Task RefuseAsync(
        HttpContext context,
        string title,
        string detail,
        int statusCode,
        string? reason = null,
        string? capability = null)
    {
        var extensions = new Dictionary<string, object?>();
        if (reason is not null)
        {
            extensions["reason"] = reason;
        }

        if (capability is not null)
        {
            extensions["capability"] = capability;
        }

        return Results.Problem(title: title, detail: detail, statusCode: statusCode, extensions: extensions)
            .ExecuteAsync(context);
    }

    /// <summary>
    /// The command type the submitted body states, or <see langword="null"/> when it states none or
    /// cannot be bound at all. The body is deserialized into the same <see cref="SubmitCommandRequest"/>
    /// with the same options the endpoint binds it with, so the gate and the handler cannot disagree
    /// about which command was submitted — a differently-cased key, a JSON <c>null</c>, and a duplicate
    /// key all resolve identically on both sides. The stream is rewound so the endpoint reads the same
    /// bytes. SPEC §9.1, §16.2, ADR-0031.
    /// </summary>
    private static async Task<AgentCommandType?> ReadCommandTypeAsync(
        HttpRequest request,
        JsonSerializerOptions options,
        CancellationToken cancellationToken)
    {
        if (request.ContentLength == 0)
        {
            return null;
        }

        request.EnableBuffering();
        try
        {
            var submitted = await JsonSerializer.DeserializeAsync<SubmitCommandRequest>(
                request.Body,
                options,
                cancellationToken);

            return submitted?.Type;
        }
        catch (JsonException)
        {
            // A malformed body is the endpoint's 400, not an authorization decision.
            return null;
        }
        finally
        {
            request.Body.Position = 0;
        }
    }
}
