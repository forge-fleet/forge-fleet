using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;

namespace ForgeFleet.ControlPlane.Authorization;

/// <summary>
/// Turns a failed <see cref="CapabilityRequirement"/> into the same problem body the command gate writes:
/// a stable <c>reason</c> and the <c>capability</c> the token lacked. The framework's default handler
/// answers a bare <c>403</c> with no body, so a client would lose the name it branches on.
/// </summary>
/// <remarks>
/// This is the decoration, not the decision. The verdict is still the authorization pipeline's — the
/// endpoint is marked <c>RequireAuthorization(policy)</c>, so the handler can never run for a caller the
/// policy refused (ADR-0031, ADR-0033). Every outcome other than a capability refusal is left to the
/// framework's handler, so an unrelated route is unaffected.
/// <para>
/// A challenge is the one exception: outside Development no authentication scheme is registered
/// (ADR-0003), so the framework's challenge throws and would answer <c>500</c> where the API promises
/// <c>401</c>. When there is no default challenge scheme to delegate to, this writes the <c>401</c>
/// directly.
/// </para>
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

        if (authorizeResult.Challenged)
        {
            // With a scheme the framework's challenge is the right answer (it sets WWW-Authenticate);
            // without one it throws, so the 401 is written here rather than surfacing as a 500. SPEC §9.1.
            if (await schemes.GetDefaultChallengeSchemeAsync() is not null)
            {
                await _default.HandleAsync(next, context, policy, authorizeResult);
                return;
            }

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
