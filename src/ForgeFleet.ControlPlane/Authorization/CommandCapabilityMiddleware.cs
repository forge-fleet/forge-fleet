using System.Text.Json;
using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.ControlPlane.AgentRuns;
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
public sealed class CommandCapabilityMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(
        HttpContext context,
        IAuthorizationService authorization,
        ICommandCapabilityPolicy policy,
        IOptions<JsonOptions> jsonOptions)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(authorization);
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(jsonOptions);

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
