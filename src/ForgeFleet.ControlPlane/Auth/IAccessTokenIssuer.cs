namespace ForgeFleet.ControlPlane.Auth;

/// <summary>
/// Mints the bearer token a configured console operator signs in with. The seam keeps the endpoint from
/// knowing how a JWT is signed, so an issuer decision can change without changing the wire contract.
/// ADR-0003.
/// </summary>
public interface IAccessTokenIssuer
{
    /// <summary>Mints a token for <paramref name="credential"/>'s actor, project, and capabilities.</summary>
    IssuedAccessToken Issue(LoginCredential credential);
}
