namespace ForgeFleet.ControlPlane.Leases;

/// <summary>
/// The machine-readable <c>reason</c> a refused claim carries. A caller branches on these rather than on the
/// problem prose, and they name which credential failed so "the Gateway is down" is distinguishable from
/// "GitHub refused the installation token" without reading the detail. SPEC §12.3, ADR-0026, ADR-0039.
/// </summary>
public static class CredentialFailureReasons
{
    /// <summary>The LLM Gateway could not be reached or failed to mint the attempt credential.</summary>
    public const string CredentialMintFailed = "CredentialMintFailed";

    /// <summary>The GitHub App installation token could not be minted, so the run was not granted work.</summary>
    public const string GitHubCredentialMintFailed = "GitHubCredentialMintFailed";
}
