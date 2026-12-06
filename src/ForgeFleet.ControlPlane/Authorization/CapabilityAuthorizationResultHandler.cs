using ForgeFleet.Contracts.Audit;
using ForgeFleet.ControlPlane.Audit;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.Extensions.DependencyInjection;

namespace ForgeFleet.ControlPlane.Authorization;

/// <summary>
/// Turns a failed <see cref="CapabilityRequirement"/> into the same problem body the command gate writes:
/// a stable <c>reason</c> and the <c>capability</c> the token lacked. The framework's default handler
/// answers a bare <c>403</c> with no body, so a client would lose the name it branches on.
/// </summary>
/// <remarks>
/// This renders the verdict; it cannot change it. The decision is the authorization pipeline's — the
/// endpoint is marked <c>RequireAuthorization(policy)</c>, so the endpoint handler never runs for a caller
/// the policy refused (ADR-0031, ADR-0033), and this class only writes the response that refusal earns.
/// It handles exactly two outcomes:
/// <list type="bullet">
/// <item>a capability refusal, where the default <c>403</c> would name nothing;</item>
/// <item>a challenge with no default challenge scheme to delegate to — outside Development none is
/// registered (ADR-0003), so the framework's challenge would throw and answer <c>500</c> where the API
/// promises <c>401</c>. With a scheme, the framework's challenge is used so <c>WWW-Authenticate</c> is
/// still set.</item>
/// </list>
/// Any other outcome goes to the framework's handler unchanged.
/// </remarks>
public sealed class CapabilityAuthorizationResultHandler(IAuthenticationSchemeProvider schemes)
    : IAuthorizationMiddlewareResultHandler
{
    private readonly AuthorizationMiddlewareResultHandler _default = new();

    public async Task HandleAsync(
        RequestDelegate next,
        HttpContext context,
        AuthorizationPolicy policy,
        PolicyAuthorizationResult authorizeResult)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(authorizeResult);

        if (authorizeResult.Challenged && await schemes.GetDefaultChallengeSchemeAsync() is null)
        {
            // No scheme outside Development (ADR-0003), so the framework's challenge would throw and answer
            // 500 where the API promises 401. With a scheme, the default branch below keeps
            // WWW-Authenticate. SPEC §9.1, §12.3.
            await Results.Problem(
                title: "Authentication required",
                detail: "This request needs an authenticated identity. Authentication is not configured yet (ADR-0003).",
                statusCode: StatusCodes.Status401Unauthorized).ExecuteAsync(context);
            return;
        }

        if (authorizeResult.Forbidden
            && authorizeResult.AuthorizationFailure?.FailedRequirements
                .OfType<CapabilityRequirement>()
                .FirstOrDefault() is { } failed)
        {
            // A refusal on a route gated by a static policy (the worker registry read, ADR-0033) never
            // reaches a handler either, so it is recorded here in its own commit — the same treatment the
            // command gate gives a refusal, for the same reason (LC-08).
            // Resolved per request from the request's scope: this handler is a singleton and the audit
            // store is scoped, so it must not capture one instance for the process's lifetime.
            var audit = context.RequestServices.GetRequiredService<IAuthorizationAudit>();
            await audit.RecordRefusalAsync(
                context.User,
                failed.Capability,
                AuditRefusalReason.ForMissingCapability(failed.Capability),
                AuditTarget.None,
                context.RequestAborted);

            // The detail cites the mechanism only: which requirement made the capability necessary is
            // the command table (SPEC §9.1) for one capability and ADR-0033 for `workers`, and a generic
            // handler cannot tell them apart, so it must not guess.
            await Results.Problem(
                title: "Capability required",
                detail: $"This request requires the '{failed.Capability}' capability, which this token does not carry. ADR-0031.",
                statusCode: StatusCodes.Status403Forbidden,
                extensions: new Dictionary<string, object?>
                {
                    ["reason"] = "CapabilityRequired",
                    ["capability"] = failed.Capability,
                }).ExecuteAsync(context);
            return;
        }

        await _default.HandleAsync(next, context, policy, authorizeResult);
    }
}
