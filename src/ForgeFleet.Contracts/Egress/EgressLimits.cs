namespace ForgeFleet.Contracts.Egress;

/// <summary>
/// Installation-level bounds a profile set may narrow but never widen. These are the
/// non-overridable restrictions from docs/egress-profiles.md §5 — a profile cannot grant a private
/// address, an IP literal, or a port outside <see cref="PermittedPorts"/>.
/// </summary>
public sealed record EgressLimits
{
    /// <summary>The only external port the reference policy permits; profiles may not add others.</summary>
    public IReadOnlySet<int> PermittedPorts { get; init; } = new HashSet<int> { 443 };

    /// <summary>
    /// Destinations no profile may allow. Matched exactly and as a suffix, so
    /// <c>api.openai.com</c> also blocks a catalog entry for it while an unrelated host is
    /// unaffected. docs/egress-profiles.md §5.
    /// </summary>
    public IReadOnlyList<string> GloballyDeniedDomains { get; init; } =
    [
        "api.openai.com",
        "api.anthropic.com",
        "ollama.com",
        "api.telegram.org",
        "pastebin.com",
        "webhook.site",
        "ngrok.io",
        "ngrok.app",
    ];

    /// <summary>
    /// Whether a destination is globally denied, by exact match or by parent domain. A global deny
    /// cannot be undone by a profile or a grant.
    /// </summary>
    public bool IsGloballyDenied(string host) =>
        GloballyDeniedDomains.Any(denied =>
            EgressDomain.Matches(denied, host, wildcard: false)
            || EgressDomain.Matches(denied, host, wildcard: true));
}
