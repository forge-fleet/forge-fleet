namespace ForgeFleet.ControlPlane.Auth;

/// <summary>
/// The body of <c>GET /v1/auth/me</c>: the actor and project the validated session names. It carries no token, because
/// the caller already holds it in the cookie this answer is about. ADR-0048.
/// </summary>
public sealed record OperatorSessionResponse(string ActorId, long ProjectId);
