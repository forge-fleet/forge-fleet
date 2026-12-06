using System.Text.Json;
using ForgeFleet.Contracts.Lifecycle;
using Microsoft.AspNetCore.Authorization;

namespace ForgeFleet.ControlPlane.Authorization;

/// <summary>
/// Refuses a command whose type the caller's token does not authorize, before the handler runs. The
/// decision is a named policy over <see cref="OperatorIdentity.HasCapability"/>, not an <c>if</c> in
/// the endpoint, because the next endpoint would have to remember to repeat it. A type the contract
/// cannot name and a type with no policy both fail closed. SPEC §9.1, §16.2, ADR-0031.
/// </summary>
public sealed class CommandCapabilityMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(
        HttpContext context,
        IAuthorizationService authorization,
        ICommandCapabilityPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(authorization);
        ArgumentNullException.ThrowIfNull(policy);

        if (context.GetEndpoint()?.Metadata.GetMetadata<RequireCommandCapabilityMetadata>() is null)
        {
            await next(context);
            return;
        }

        if (OperatorIdentity.ActorIdOf(context.User) is null)
        {
            await RefuseAsync(
                context,
                "Authentication required",
                "Command submission needs an authenticated operator identity. Authentication is not configured yet (ADR-0003).",
                StatusCodes.Status401Unauthorized);
            return;
        }

        var (stated, type) = await ReadCommandTypeAsync(context.Request, context.RequestAborted);

        // A body that states no type is not an authorization answer: the endpoint returns its own 400
        // naming the missing field, rather than a capability the caller never needed.
        if (!stated)
        {
            await next(context);
            return;
        }

        // A stated type this build cannot name is refused here rather than handed to the applier, where
        // an undefined numeric enum would surface as a state rejection instead of a policy answer.
        if (type is null)
        {
            await RefuseAsync(
                context,
                "Capability required",
                "The command 'type' is not a command type this build defines, so it has no authorization policy and is refused. SPEC §9.1.",
                StatusCodes.Status403Forbidden,
                reason: "CapabilityPolicyMissing");
            return;
        }

        if (policy.RequiredCapability(type.Value) is not { } capability)
        {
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
            await RefuseAsync(
                context,
                "Capability required",
                $"The command type '{type}' requires the '{capability}' capability, which this token does not carry. SPEC §9.1.",
                StatusCodes.Status403Forbidden,
                reason: "CapabilityRequired",
                capability);
            return;
        }

        await next(context);
    }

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
    /// Whether the body states a type at all, and which one when this build can name it. A stated type
    /// that cannot be named is reported as stated with no value. The stream is rewound so the endpoint
    /// binds the same bytes.
    /// </summary>
    private static async Task<(bool Stated, AgentCommandType? Type)> ReadCommandTypeAsync(
        HttpRequest request,
        CancellationToken cancellationToken)
    {
        if (request.ContentLength == 0)
        {
            return (false, null);
        }

        request.EnableBuffering();
        try
        {
            using var document = await JsonDocument.ParseAsync(request.Body, cancellationToken: cancellationToken);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("type", out var element))
            {
                return (false, null);
            }

            if (element.ValueKind == JsonValueKind.String
                && Enum.TryParse<AgentCommandType>(element.GetString(), ignoreCase: true, out var parsed)
                && Enum.IsDefined(parsed))
            {
                return (true, parsed);
            }

            // The enum converter accepts a numeric value too, so a defined number is the same command.
            if (element.ValueKind == JsonValueKind.Number
                && element.TryGetInt32(out var number)
                && Enum.IsDefined(typeof(AgentCommandType), number))
            {
                return (true, (AgentCommandType)number);
            }

            return (true, null);
        }
        catch (JsonException)
        {
            // A malformed body is the endpoint's 400, not an authorization decision.
            return (false, null);
        }
        finally
        {
            request.Body.Position = 0;
        }
    }
}
