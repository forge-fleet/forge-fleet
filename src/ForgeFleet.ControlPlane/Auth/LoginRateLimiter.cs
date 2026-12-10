namespace ForgeFleet.ControlPlane.Auth;

/// <summary>
/// The name of the sign-in rate-limit policy, and the partition a sign-in counts against. They live beside the login
/// endpoint so the endpoint and the host's registration cannot name different policies; a typo would otherwise
/// silently leave sign-in unlimited. ADR-0047.
/// </summary>
public static class LoginRateLimiter
{
    public const string PolicyName = "SignIn";

    /// <summary>
    /// The partition a sign-in counts against: the client address, and the budget it is counted under. The rate-limit
    /// policy callback is synchronous, so the username in the JSON body is not available here; partitioning by address
    /// alone is right for a direct caller and for the loopback stack. Behind a proxy every client shares the proxy's
    /// address, so such a deployment must enable forwarded headers (<c>UseForwardedHeaders</c>) with
    /// <c>KnownProxies</c>/<c>KnownNetworks</c> set to that proxy, or the budget is the proxy's and a spoofed header can
    /// skip it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The budget is part of the key because <c>GetFixedWindowLimiter</c> builds a limiter the first time a partition is
    /// seen and caches it by that key. A key of the address alone would keep the first request's numbers for the life
    /// of the host.
    /// </para>
    /// <para>
    /// <b>The limiter is per process.</b> With several Control Plane instances, a caller can spend the budget against
    /// each one, so the "lockout threshold is above the budget" invariant holds per instance, not globally. The lock —
    /// a database row — is the only cross-instance control. That is an accepted PoC residual, stated in ADR-0047; a
    /// shared budget needs a durable counter, which is the same table this store already writes.
    /// </para>
    /// </remarks>
    public static string PartitionKey(HttpContext context, LoginOptions login)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(login);

        var address = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        return $"{address}|{login.RateLimitPermitLimit.ToString(System.Globalization.CultureInfo.InvariantCulture)}|{login.RateLimitWindow}";
    }


}
