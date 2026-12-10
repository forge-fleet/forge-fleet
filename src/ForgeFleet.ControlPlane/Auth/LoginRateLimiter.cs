namespace ForgeFleet.ControlPlane.Auth;

/// <summary>
/// The name of the sign-in rate-limit policy. It lives beside the login endpoint so the endpoint and the host's
/// registration cannot name different policies; a typo would otherwise silently leave sign-in unlimited. ADR-0047.
/// </summary>
public static class LoginRateLimiter
{
    public const string PolicyName = "SignIn";
}
