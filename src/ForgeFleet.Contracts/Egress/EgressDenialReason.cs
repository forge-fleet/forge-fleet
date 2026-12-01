namespace ForgeFleet.Contracts.Egress;

/// <summary>
/// Why a destination was refused. Recorded in the audit event as a stable code so a denial can be
/// explained without storing the request. docs/egress-profiles.md §11.
/// </summary>
public enum EgressDenialReason
{
    /// <summary>The destination was allowed.</summary>
    None,

    /// <summary>An address literal was used instead of a name.</summary>
    IpLiteral,

    /// <summary>The host name could not be normalized to a canonical form.</summary>
    InvalidHost,

    /// <summary>The port is not in the effective port set.</summary>
    PortNotAllowed,

    /// <summary>An explicit deny matched, and deny beats allow.</summary>
    DeniedDomain,

    /// <summary>Nothing in the effective allowlist matched.</summary>
    DomainNotAllowed,
}
