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
        endpoints.MapPost("/v1/auth/login", LoginAsync);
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
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(issuer);
        ArgumentNullException.ThrowIfNull(users);
        ArgumentNullException.ThrowIfNull(environment);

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

        var issued = issuer.Issue(user);
        return Results.Ok(new LoginResponse(issued.Token, issued.ExpiresAt));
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
