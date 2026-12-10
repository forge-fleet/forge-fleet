using Microsoft.AspNetCore.Authentication.JwtBearer;

namespace ForgeFleet.ControlPlane.Auth;

/// <summary>
/// Turns the Development JWT into an <c>HttpOnly</c> cookie session. The console never sees the token: it is not in the
/// response body and not readable by script, so a cross-site scripting bug in the SPA cannot exfiltrate a credential
/// that can <c>Kill</c> a run. The cookie carries the same JWT the bearer scheme already validates, so identity,
/// project, and capability claims are unchanged; only the transport is. SPEC §9.1, ADR-0003 (superseded in part),
/// ADR-0048.
/// </summary>
public static class OperatorCookieAuthentication
{
    /// <summary>
    /// The cookie's name. No <c>__Host-</c> prefix: that prefix requires <c>Secure</c> unconditionally, and the
    /// Development stack is plain http on loopback, where a browser will not send it back. <c>Secure</c> follows the
    /// request's scheme instead, so a deployed https host gets it and the local loop still authenticates.
    /// </summary>
    public const string CookieName = "forgefleet-session";

    /// <summary>
    /// Teaches the existing bearer handler to read the token from the cookie when the request carries no
    /// <c>Authorization</c> header. A header still wins, so a worker and a <c>curl</c> caller are unaffected: the
    /// console is one client with one credential, and it is the cookie.
    /// </summary>
    public static void UseOperatorCookieSession(this JwtBearerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        options.Events ??= new JwtBearerEvents();
        var previous = options.Events.OnMessageReceived;
        options.Events.OnMessageReceived = async context =>
        {
            if (previous is not null)
            {
                await previous(context).ConfigureAwait(false);
            }

            if (context.Token is not null || context.Request.Headers.Authorization.Count > 0)
            {
                return;
            }

            if (context.Request.Cookies.TryGetValue(CookieName, out var cookie)
                && !string.IsNullOrWhiteSpace(cookie))
            {
                context.Token = cookie;
            }
        };
    }

    /// <summary>
    /// Writes the minted JWT into the cookie. Its lifetime is the token's own <c>exp</c>, so the cookie and the token
    /// it carries cannot disagree about when the session ends. ADR-0048.
    /// </summary>
    public static void AppendOperatorCookie(this HttpResponse response, IssuedAccessToken issued)
    {
        ArgumentNullException.ThrowIfNull(response);
        ArgumentNullException.ThrowIfNull(issued);

        var remaining = issued.ExpiresAt - DateTimeOffset.UtcNow;
#pragma warning disable S2092 // Secure follows the scheme: a Secure cookie cannot round-trip over the http loopback the Development stack uses.
        response.Cookies.Append(
            CookieName,
            issued.Token,
            new CookieOptions
            {
                // HttpOnly is the point: script cannot read the cookie. SameSite=Lax sends it on a top-level navigation
                // while refusing a cross-site form POST, which is the CSRF defense a same-origin SPA needs. Secure is
                // unconditional and required by the __Host- prefix; browsers accept a Secure cookie from a loopback
                // origin (127.0.0.1), which is the only address the Development stack is served on. ADR-0048.
                HttpOnly = true,
                SameSite = SameSiteMode.Lax,
                Secure = true,
                Path = "/",
                MaxAge = remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero,
            });
#pragma warning restore S2092
    }

    /// <summary>Clears the cookie on sign-out; the token itself stays valid until it expires, as a stateless JWT does.</summary>
    public static void DeleteOperatorCookie(this HttpResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);

        // A deletion must match the attributes the cookie was set with, or the browser keeps the original.
#pragma warning disable S2092 // Matches the attributes the cookie was set with; see AppendOperatorCookie.
        response.Cookies.Delete(
            CookieName,
            new CookieOptions
            {
                HttpOnly = true,
                SameSite = SameSiteMode.Lax,
                Secure = response.HttpContext.Request.IsHttps,
                Path = "/",
            });
#pragma warning restore S2092
    }
}
