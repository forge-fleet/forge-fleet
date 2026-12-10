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
    /// The budget is part of the key because <c>GetFixedWindowLimiter</c> builds a limiter the first time a partition is
    /// seen and caches it by that key. A key of the address alone would keep the first request's numbers for the life
    /// of the host, so a changed setting — including a test's — would not take effect. ADR-0047.
    /// </remarks>
    public static string PartitionKey(HttpContext context, LoginOptions login)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(login);

        var address = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        return $"{HostSalt}|{address}|{login.RateLimitPermitLimit.ToString(System.Globalization.CultureInfo.InvariantCulture)}|{login.RateLimitWindow}";
    }

    /// <summary>
    /// A per-host salt for the partition. A test process builds many hosts, and a host built by
    /// <c>WebApplicationFactory</c> has no remote address, so without this two hosts would share the <c>unknown</c>
    /// partition and one test's budget would refuse another's first request. A deployed host has one salt for its
    /// lifetime, so the key is still the client address there. ADR-0047.
    /// </summary>
    public static string HostSalt { get; } = Guid.NewGuid().ToString("N");
}
