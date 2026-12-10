namespace ForgeFleet.ControlPlane.Auth;

/// <summary>
/// The body of a successful <c>POST /v1/auth/login</c>. The token is a bearer credential for the configured
/// project; the console holds it in memory and lets the API answer <c>401</c> when it expires. ADR-0003.
/// </summary>
public sealed record LoginResponse(string Token, DateTimeOffset ExpiresAt);
