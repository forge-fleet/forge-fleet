namespace ForgeFleet.Contracts.Egress;

/// <summary>
/// One reusable, named set of external destinations. A profile is catalogue data, not an
/// assignment: which profile a workload gets is decided by the Control Plane and compiled by
/// the reconciler, so adding a domain here changes a template, not a running agent. SPEC §18.
/// </summary>
/// <remarks>
/// Global restrictions (private ranges, IP literals, metadata endpoints) are deliberately not
/// fields on a profile. They are enforced by the compiler for every workload and cannot be
/// widened by profile data, which is what stops a new profile from weakening the platform.
/// See docs/egress-profiles.md §3.1 and §5.
/// </remarks>
public sealed record EgressProfile
{
    /// <summary>Canonical profile name, for example <c>docs-dotnet</c>.</summary>
    public required string Name { get; init; }

    /// <summary>
    /// Profiles this one extends. Expanded recursively with cycle rejection; an inheriting
    /// profile can only add destinations, never remove a parent's. docs/egress-profiles.md §3.1.
    /// </summary>
    public IReadOnlyList<string> Inherits { get; init; } = [];

    /// <summary>
    /// External destinations this profile adds. Exact host names, or <c>*.example.com</c> which
    /// matches subdomains only, never the apex. docs/egress-profiles.md §3.1.
    /// </summary>
    public IReadOnlyList<string> AllowedDomains { get; init; } = [];

    /// <summary>
    /// Destinations denied even if an inherited profile or a temporary grant would allow them.
    /// Deny always beats allow. docs/egress-profiles.md §3.1.
    /// </summary>
    public IReadOnlyList<string> DeniedDomains { get; init; } = [];

    /// <summary>
    /// Ports this profile may reach. The reference policy permits 443 only; a profile cannot
    /// widen the installation-level port set. docs/egress-profiles.md §3.2.
    /// </summary>
    public IReadOnlyList<int> AllowedPorts { get; init; } = [443];
}
