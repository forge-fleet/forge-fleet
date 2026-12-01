namespace ForgeFleet.Contracts.Egress;

/// <summary>
/// A compiled Squid configuration fragment for one effective policy: the ACL lines and the
/// matching <c>http_access</c> order. Deterministic, so a test can compare it byte for byte and a
/// reconciler can detect "unchanged" without re-parsing. docs/egress-profiles.md §9.3.
/// </summary>
/// <remarks>
/// This produces configuration, not enforcement. Writing it to the proxy and reloading it is the
/// reconciler's job, and the proxy is the component that actually refuses traffic. Keeping the
/// rendering here lets it be tested without a running Squid.
/// </remarks>
public sealed record SquidAcl
{
    /// <summary>Stable ACL name this policy's destinations are grouped under. Per workload, so two
    /// workloads reloading at once cannot overwrite each other's list.</summary>
    public required string AclName { get; init; }

    /// <summary>The rendered configuration, ready to include in the proxy's config.</summary>
    public required string Configuration { get; init; }
}
