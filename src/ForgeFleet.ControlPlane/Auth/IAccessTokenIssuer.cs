namespace ForgeFleet.ControlPlane.Auth;

/// <summary>
/// Mints the bearer token a configured console operator signs in with. The seam keeps the endpoint from
/// knowing how a JWT is signed, so an issuer decision can change without changing the wire contract.
/// ADR-0003.
/// </summary>
public interface IAccessTokenIssuer
{
    /// <summary>Mints a token for <paramref name="user"/>'s actor, project, and capabilities.</summary>
    IssuedAccessToken Issue(User user);

    /// <summary>
    /// Mints a token for an arbitrary subject. Separate from <see cref="Issue(User)"/> because a worker is not a console
    /// user: it has no password and belongs to no project, and minting one must not require a row in the user table where
    /// nothing checks it. ADR-0003, ADR-0025, ADR-0047.
    /// </summary>
    IssuedAccessToken Issue(AccessTokenSubject subject);
}
