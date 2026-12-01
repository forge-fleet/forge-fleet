namespace ForgeFleet.Contracts.Egress;

/// <summary>
/// Installation-level bounds a profile set may narrow but never widen. These are the
/// non-overridable restrictions from docs/egress-profiles.md §5: a profile cannot grant an IP
/// literal or a port outside <see cref="PermittedPorts"/>, and the installation operator decides
/// which hosts no profile may reach.
/// </summary>
/// <remarks>
/// The global deny list is data, not a compiled-in constant. The catalog of forbidden destinations
/// (direct model APIs, paste sites, tunnels, the installation's own provider endpoints) changes
/// with the installation and is owned by the operator, so it belongs in configuration next to the
/// proxy settings. A default here would be a silent policy an operator never chose and cannot see
/// in their own config; docs/egress-profiles.md §9.1 puts installation restrictions under operator
/// ownership for exactly that reason.
/// </remarks>
public sealed record EgressLimits
{
    /// <summary>
    /// The external ports the installation permits. The reference policy is 443 only; the set is
    /// explicit rather than defaulted so a deployment states what it allows.
    /// </summary>
    public required IReadOnlySet<int> PermittedPorts { get; init; }

    /// <summary>
    /// Destinations no profile may allow, by exact host or parent domain. Empty is a valid choice
    /// for an installation with no additional global denies, but the profile model still refuses
    /// IP literals and ports outside the permitted set.
    /// </summary>
    public IReadOnlyList<string> GloballyDeniedDomains { get; init; } = [];

    /// <summary>
    /// The reference limits: HTTPS only, no global denies beyond what the catalog must not name.
    /// A deployment substitutes its own list from configuration; this exists so tests and a
    /// default profile resolution do not have to invent one.
    /// </summary>
    public static EgressLimits Reference { get; } = new()
    {
        PermittedPorts = new HashSet<int> { 443 },
    };

    /// <summary>
    /// Whether a destination is globally denied, by exact match or by parent domain. A global deny
    /// cannot be undone by a profile or a grant. docs/egress-profiles.md §5.
    /// </summary>
    public bool IsGloballyDenied(string host) =>
        GloballyDeniedDomains.Any(denied =>
            EgressDomain.Matches(denied, host, wildcard: false)
            || EgressDomain.Matches(denied, host, wildcard: true));
}
