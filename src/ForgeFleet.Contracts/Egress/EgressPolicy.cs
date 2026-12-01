namespace ForgeFleet.Contracts.Egress;

/// <summary>
/// The effective policy for one workload: the flattened, inheritance-free result of expanding a
/// set of profiles. This is what the compiler hands to the proxy, and it is a value, so the same
/// input always produces the same ACL. docs/egress-profiles.md §3.1, §9.3.
/// </summary>
/// <remarks>
/// The proxy never sees <see cref="EgressProfile"/>. Resolution happens once, here, so a bug in
/// inheritance cannot become a bug in enforcement, and the audit record can name exactly which
/// destinations were allowed without replaying the graph.
/// </remarks>
public sealed record EgressPolicy
{
    /// <summary>Sorted, de-duplicated exact host names. No wildcards.</summary>
    public required IReadOnlyList<string> ExactDomains { get; init; }

    /// <summary>
    /// Sorted, de-duplicated wildcard suffixes without the leading <c>*.</c> — for example
    /// <c>example.com</c> from <c>*.example.com</c>. Matching is label-boundary aware.
    /// </summary>
    public required IReadOnlyList<string> WildcardDomains { get; init; }

    /// <summary>Sorted, de-duplicated denied host names. Deny beats allow in <see cref="Evaluate"/>.</summary>
    public required IReadOnlyList<string> DeniedDomains { get; init; }

    /// <summary>Sorted, de-duplicated permitted ports, intersected with the installation maximum.</summary>
    public required IReadOnlyList<int> Ports { get; init; }

    /// <summary>
    /// True when the policy permits no external destination at all — the <c>offline</c> case.
    /// The reconciler treats this as "do not start a credential-bearing workload unless it is
    /// explicitly an offline workload". docs/egress-profiles.md §4.6.
    /// </summary>
    public bool IsOffline => ExactDomains.Count == 0 && WildcardDomains.Count == 0;

    /// <summary>Whether this policy permits a destination on a port. Deny wins.</summary>
    public bool Allows(string host, int port) => Evaluate(host, port).IsAllowed;

    /// <summary>
    /// The reason for the decision, so a denial can be explained to the agent and audited without
    /// recording the request body. The proxy enforces the same rules; this exists so a test can
    /// assert them without a proxy. docs/egress-profiles.md §2.2, §11.
    /// </summary>
    public EgressDecision Evaluate(string host, int port)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);

        // IP literals are refused before anything else: a workload that resolves a host must not
        // be able to skip the name allowlist by connecting to the address it resolved itself.
        // docs/egress-profiles.md §2.2, §5.
        if (EgressDomain.TryParseIpLiteral(host, out _))
        {
            return EgressDecision.Deny(EgressDenialReason.IpLiteral);
        }

        if (!EgressDomain.TryNormalize(host, out var normalized))
        {
            return EgressDecision.Deny(EgressDenialReason.InvalidHost);
        }

        if (!Ports.Contains(port))
        {
            return EgressDecision.Deny(EgressDenialReason.PortNotAllowed);
        }

        if (DeniedDomains.Any(d => EgressDomain.Matches(d, normalized, wildcard: false)))
        {
            return EgressDecision.Deny(EgressDenialReason.DeniedDomain);
        }

        if (ExactDomains.Any(d => string.Equals(d, normalized, StringComparison.Ordinal)))
        {
            return EgressDecision.Allow();
        }

        if (WildcardDomains.Any(d => EgressDomain.Matches(d, normalized, wildcard: true)))
        {
            return EgressDecision.Allow();
        }

        return EgressDecision.Deny(EgressDenialReason.DomainNotAllowed);
    }
}
