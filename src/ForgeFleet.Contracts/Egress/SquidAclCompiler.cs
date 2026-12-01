using System.Text;

namespace ForgeFleet.Contracts.Egress;

/// <summary>
/// Renders an <see cref="EgressPolicy"/> into a Squid snippet. The deny line is emitted before the
/// allow line on purpose: Squid takes the first matching <c>http_access</c> rule, so a deny that is
/// listed after an allow never fires. docs/egress-profiles.md §3.1 (deny beats allow), §9.3.
/// </summary>
/// <remarks>
/// Only <c>CONNECT</c> is permitted, which is HTTPS through the proxy; there is no plain-HTTP rule,
/// because the reference policy allows 443 only. Ports beyond 443 would need their own rule and
/// are refused at resolution time by <see cref="EgressLimits"/>.
/// </remarks>
public static class SquidAclCompiler
{
    /// <summary>
    /// Compiles a policy for one workload. <paramref name="aclName"/> is the workload identifier,
    /// which becomes the Squid ACL name and must be safe as a Squid token.
    /// </summary>
    public static SquidAcl Compile(EgressPolicy policy, string aclName)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentException.ThrowIfNullOrWhiteSpace(aclName);

        if (!IsValidSquidName(aclName))
        {
            throw new ArgumentException(
                $"'{aclName}' is not usable as a Squid ACL name: use letters, digits, '-' and '.'.",
                nameof(aclName));
        }

        var allowAcl = $"{aclName}_allow";
        var denyAcl = $"{aclName}_deny";

        var builder = new StringBuilder();
        builder.Append("# Workload ").Append(aclName).AppendLine(" — generated from an EgressPolicy; do not edit by hand.");

        // `all` is the destination set every Squid configuration already defines; asserting it
        // here would be a duplicate, so the terminal rule below names it directly rather than
        // inventing a per-workload catch-all that would match nothing.

        // A policy with no destinations still needs a rule, or Squid falls through to its default.
        // An empty ACL matches nothing, so the deny below is what keeps the workload offline.
        foreach (var domain in policy.ExactDomains)
        {
            AppendDstDomain(builder, allowAcl, domain);
        }

        foreach (var suffix in policy.WildcardDomains)
        {
            // Squid's leading-dot form is the correct wildcard: it matches the apex and every
            // subdomain. The stricter "subdomains only" rule in docs (§3.1) is enforced by
            // EgressPolicy.Evaluate; the ACL is the coarse outer bound the proxy applies.
            AppendDstDomain(builder, allowAcl, "." + suffix);
        }

        foreach (var domain in policy.DeniedDomains)
        {
            AppendDstDomain(builder, denyAcl, domain);
        }

        if (policy.DeniedDomains.Count > 0)
        {
            builder.Append("http_access deny ").Append(denyAcl).AppendLine();
        }

        if (!policy.IsOffline)
        {
            builder.Append("http_access allow CONNECT ").Append(allowAcl).AppendLine();
        }

        // The terminal deny keeps a workload from inheriting a later, broader rule in the main
        // config: every request not already allowed above is refused, including plain HTTP, any
        // port other than 443, and direct IP destinations. docs/egress-profiles.md §3.1, §9.3.
        builder.Append("http_access deny ").AppendLine("all");

        return new SquidAcl { AclName = aclName, Configuration = builder.ToString() };
    }

    /// <summary>
    /// One <c>acl &lt;name&gt; dstdomain &lt;entry&gt;</c> line. Three call sites build the same
    /// shape, and a mistyped Squid keyword produces a config that fails to parse rather than one
    /// that denies, so the spelling lives in exactly one place.
    /// </summary>
    private static void AppendDstDomain(StringBuilder builder, string acl, string entry) =>
        builder.AppendLine($"acl {acl} dstdomain {entry}");

    private static bool IsValidSquidName(string name) =>
        name.Length <= 64
        && char.IsAsciiLetter(name[0])
        && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.');
}
