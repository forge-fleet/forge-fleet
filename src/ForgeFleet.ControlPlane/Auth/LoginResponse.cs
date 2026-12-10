namespace ForgeFleet.ControlPlane.Auth;

/// <summary>
/// The body of a successful <c>POST /v1/auth/login</c>. It carries no token: the credential is the <c>HttpOnly</c>
/// session cookie set on the same response, and <see cref="ExpiresAt"/> is what the console can show without reading
/// it. ADR-0048.
/// </summary>
public sealed record LoginResponse(DateTimeOffset ExpiresAt);
