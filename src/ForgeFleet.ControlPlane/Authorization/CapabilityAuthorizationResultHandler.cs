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
/// policy refused (ADR-0031, ADR-0033). Every other outcome, including the <c>401</c> challenge for an
/// unauthenticated caller, is left to the framework's handler so an unrelated route is unaffected.
/// </remarks>
public sealed class CapabilityAuthorizationResultHandler : IAuthorizationMiddlewareResultHandler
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

        // A challenge has no failure to name, and a success is not a refusal: both are the
        // framework's to answer, so this only adds a body to a forbidden capability.
        if (authorizeResult.Forbidden
            && authorizeResult.AuthorizationFailure?.FailedRequirements
                .OfType<CapabilityRequirement>()
                .FirstOrDefault() is { } failed)
        {
            await Results.Problem(
                title: "Capability required",
                detail: $"This request requires the '{failed.Capability}' capability, which this token does not carry. SPEC §9.1, ADR-0031.",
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
