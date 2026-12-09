namespace ForgeFleet.ControlPlane.Leases;

/// <summary>
/// The machine-readable <c>reason</c> a refused claim carries. A caller branches on these rather than on the
/// problem prose, and they name which credential failed so "the Gateway is down" is distinguishable from
/// "GitHub refused the installation token" without reading the detail. SPEC §12.3, ADR-0026, ADR-0039.
/// </summary>
public static class CredentialFailureReasons
{
    /// <summary>
    /// A credential the claim needs could not be minted, so the run was not granted work and stays claimable.
    /// One code for both credentials: issue #75 names this value, and a client branches on "the claim has no
    /// credential" rather than on which of the two failed — the problem's detail says that. ADR-0026, ADR-0039.
    /// </summary>
    public const string CredentialMintFailed = "CredentialMintFailed";
}
