using System.Globalization;
using System.Security.Claims;
using ForgeFleet.ControlPlane.Projects;
using Microsoft.Extensions.Options;

namespace ForgeFleet.ControlPlane.Auth;

/// <summary>
/// The console's one unauthenticated endpoint: exchange configured credentials for a project-scoped bearer
/// token. It issues identity only; the authorization policy and the project-ownership check remain on the
/// endpoints the token is later used against. SPEC §9.1, §12.3, ADR-0003, ADR-0030.
/// </summary>
public static class LoginEndpoints
{
    public static IEndpointRouteBuilder MapLoginEndpoints(this IEndpointRouteBuilder endpoints)
    {
        // Rate-limited per client address: a wrong password costs one permit from a ten-a-minute window, so an online
        // guess is throttled while an operator who mistypes is not. Lockout handles the per-account case. ADR-0047.
        endpoints.MapPost("/v1/auth/login", LoginAsync).RequireRateLimiting(LoginRateLimiter.PolicyName);
        endpoints.MapPost("/v1/auth/logout", Logout);
        endpoints.MapGet("/v1/auth/me", CurrentOperator);
        return endpoints;
    }

    /// <summary>
    /// <c>200</c> with a token for a matching configured credential, <c>401</c> for any mismatch, and
    /// <c>400</c> for a body field the server refuses. An install without configured credentials answers
    /// <c>503</c> rather than treating every caller as having no password.
    /// </summary>
    private static async Task<IResult> LoginAsync(
        LoginRequest? request,
        IOptions<LoginOptions> options,
        IAccessTokenIssuer issuer,
        IUserStore users,
        IHostEnvironment environment,
        HttpResponse response,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(issuer);
        ArgumentNullException.ThrowIfNull(users);
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(response);

        var configured = options.Value;
        if (!environment.IsDevelopment())
        {
            return Problem(
                "Login is not available",
                "The production identity issuer is not selected yet (ADR-0003). This endpoint issues only the "
                + "Development token and is unavailable outside Development.",
                StatusCodes.Status503ServiceUnavailable,
                LoginErrorCode.LoginDisabled);
        }

        if (!configured.Enabled)
        {
            return Problem(
                "Login is not configured",
                "This Control Plane has no console login issuer. Configure ControlPlane:Auth for the Development issuer "
                + "(ADR-0003); the production issuer is deferred and is not replaced by an accept-all fallback.",
                StatusCodes.Status503ServiceUnavailable,
                LoginErrorCode.LoginDisabled);
        }

        if (request?.UnknownFields is { Count: > 0 } unknown)
        {
            return Problem(
                "Invalid login",
                $"Unsupported login field(s): {string.Join(", ", unknown.Keys)}.",
                StatusCodes.Status400BadRequest,
                LoginErrorCode.UnsupportedField);
        }

        if (string.IsNullOrWhiteSpace(request?.Username) || string.IsNullOrEmpty(request.Password))
        {
            return InvalidCredentials();
        }

        // A user is a row, so two instances read the same set and a user created at runtime can sign in without a
        // restart. The store answers an unknown user and a wrong password the same way. ADR-0047.
        var user = await users.AuthenticateAsync(request.Username.Trim(), request.Password, cancellationToken);
        if (user is null)
        {
            return InvalidCredentials();
        }

        // The token leaves in an HttpOnly cookie, not in the body: the console cannot read it and script cannot steal
        // it. The response says only when the session ends. ADR-0048.
        var issued = issuer.Issue(user);
        response.AppendOperatorCookie(issued);
        // The answer carries a credential in a header; a shared cache must not keep it. ADR-0048.
        response.Headers.CacheControl = "no-store";
        return Results.Ok(new LoginResponse(issued.ExpiresAt));
    }

    /// <summary>
    /// Who the cookie's caller is, so the console can restore a session after a reload without ever reading the token.
    /// The claims come from the validated bearer identity, exactly as every other endpoint reads them; this endpoint
    /// adds no authority. <c>401</c> when there is no valid cookie. ADR-0048.
    /// </summary>
    private static IResult CurrentOperator(ClaimsPrincipal user, HttpResponse response)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(response);
        response.Headers.CacheControl = "no-store";

        // The project claim is the request a project-scoped endpoint proves ownership of; here it is only reported back
        // so the console can address the caller's own project. A caller with no identity is refused. ADR-0030, ADR-0048.
        if (OperatorIdentity.ActorIdOf(user) is not { } actorId
            || user.FindFirstValue(ProjectIdentity.ClaimType) is not { Length: > 0 } projectClaim
            || !long.TryParse(projectClaim, NumberStyles.Integer, CultureInfo.InvariantCulture, out var projectId))
        {
            return Problem(
                "Authentication required",
                "No session cookie names an operator and a project.",
                StatusCodes.Status401Unauthorized,
                LoginErrorCode.InvalidCredentials);
        }

        // The console uses the expiry for display only; the bearer pipeline has already refused an expired token, so a
        // valid session is the answer. The cookie's own MaxAge is what ends it. ADR-0048.
        return Results.Ok(new OperatorSessionResponse(actorId, projectId));
    }

    /// <summary>
    /// Clears the session cookie. It is not authenticated and always <c>204</c>: signing out is idempotent, and a
    /// caller with no cookie is already signed out. The token itself stays valid until it expires, because it is a
    /// stateless JWT; a server-side revocation list is not part of this decision. ADR-0048.
    /// </summary>
    private static IResult Logout(HttpResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);

        response.DeleteOperatorCookie();
        response.Headers.CacheControl = "no-store";
        return Results.NoContent();
    }

    private static IResult InvalidCredentials() =>
        Problem(
            "Authentication failed",
            "The username or password is not valid.",
            StatusCodes.Status401Unauthorized,
            LoginErrorCode.InvalidCredentials);

    private static IResult Problem(string title, string detail, int statusCode, LoginErrorCode code) =>
        Results.Problem(
            title: title,
            detail: detail,
            statusCode: statusCode,
            extensions: new Dictionary<string, object?> { ["reason"] = code.ToString() });
}
