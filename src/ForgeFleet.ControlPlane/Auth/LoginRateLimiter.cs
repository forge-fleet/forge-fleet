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
    /// The client address. The rate-limit policy callback is synchronous, so the username in the JSON body is not
    /// available here; partitioning by address alone is right for a direct caller and for the loopback stack. Behind a
    /// proxy every client would share the proxy's address, so such a deployment must enable forwarded headers
    /// (<c>UseForwardedHeaders</c>) or the budget is the proxy's, not the caller's.
    /// </summary>
    public static string PartitionKey(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        return context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
    }
}
