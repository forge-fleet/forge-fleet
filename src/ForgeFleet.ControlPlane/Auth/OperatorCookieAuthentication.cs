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
    /// The cookie's name. No <c>__Host-</c> prefix, because that prefix also forbids a <c>Domain</c> and requires the
    /// cookie to be <c>Secure</c>; the name is a plain identifier and the flags below are what matter.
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
        response.Cookies.Append(
            CookieName,
            issued.Token,
            new CookieOptions
            {
                // HttpOnly is the point: script cannot read the cookie. SameSite=Lax sends it on a top-level navigation
                // while refusing a cross-site form POST, which is the CSRF defense a same-origin SPA needs. Secure is
                // unconditional: a browser treats 127.0.0.1 and localhost as trustworthy origins, where the Secure
                // attribute's https requirement is waived, so the Development loop works and a deployed https host is
                // already covered. ADR-0048.
                HttpOnly = true,
                SameSite = SameSiteMode.Lax,
                Secure = true,
                Path = "/",
                MaxAge = remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero,
            });
    }

    /// <summary>Clears the cookie on sign-out; the token itself stays valid until it expires, as a stateless JWT does.</summary>
    public static void DeleteOperatorCookie(this HttpResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);

        // A deletion must match the attributes the cookie was set with, or the browser keeps the original.
        response.Cookies.Delete(
            CookieName,
            new CookieOptions { HttpOnly = true, SameSite = SameSiteMode.Lax, Secure = true, Path = "/" });
    }
}
