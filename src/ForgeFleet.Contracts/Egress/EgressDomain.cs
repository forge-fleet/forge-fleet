using System.Globalization;
using System.Net;

namespace ForgeFleet.Contracts.Egress;

/// <summary>
/// Host-name normalization and matching shared by the compiler and the policy. One implementation
/// so the proxy ACL a test asserts and the decision the Gateway explains cannot disagree about
/// what "the same host" means. docs/egress-profiles.md §3.1.
/// </summary>
public static class EgressDomain
{
    /// <summary>
    /// Canonical form: lower-case, no trailing dot, no scheme, no port. Returns false for anything
    /// that is not a bare DNS name, so the caller refuses rather than guesses.
    /// </summary>
    public static bool TryNormalize(string host, out string normalized)
    {
        normalized = string.Empty;

        if (string.IsNullOrWhiteSpace(host))
        {
            return false;
        }

        var value = host.Trim();

        // A scheme, path, port, or user-info means the caller passed a URL, not a host.
        if (value.Contains("://", StringComparison.Ordinal)
            || value.Contains('/', StringComparison.Ordinal)
            || value.Contains('@', StringComparison.Ordinal)
            || value.Contains('?', StringComparison.Ordinal)
            || value.Contains('#', StringComparison.Ordinal))
        {
            return false;
        }

        // A trailing dot is the DNS root and is equivalent to no dot; strip before comparing.
        value = value.TrimEnd('.');

        if (value.Length == 0)
        {
            return false;
        }

        // Unicode hosts are compared in their ASCII (punycode) form, which is what the proxy sees.
        if (!value.All(c => c < 128))
        {
            try
            {
                value = new IdnMapping().GetAscii(value);
            }
            catch (ArgumentException)
            {
                return false;
            }
        }

        value = value.ToLowerInvariant();

        if (value.Length > 253)
        {
            return false;
        }

        // Every label must be valid; All short-circuits on the first bad one.
        if (!value.Split('.').All(IsValidLabel))
        {
            return false;
        }

        normalized = value;
        return true;
    }

    /// <summary>
    /// True when the destination is an IPv4 or IPv6 literal, including the bracketed IPv6 form.
    /// Literals are always denied: an allowlist is a list of names. docs/egress-profiles.md §2.2.
    /// </summary>
    public static bool TryParseIpLiteral(string host, out IPAddress? address)
    {
        address = null;

        if (string.IsNullOrWhiteSpace(host))
        {
            return false;
        }

        var value = host.Trim();

        if (value.StartsWith('[') && value.EndsWith(']'))
        {
            value = value[1..^1];
        }

        // Require a recognizable shape first: IPAddress.TryParse also accepts "1.1" and "127.1",
        // which are not address literals a workload would mean and should fall through to the
        // name path instead of being silently treated as an address.
        var isV4 = value.Count(c => c == '.') == 3 && value.All(c => char.IsAsciiDigit(c) || c == '.');
        var isV6 = value.Contains(':');

        if (!isV4 && !isV6)
        {
            return false;
        }

        return IPAddress.TryParse(value, out address);
    }

    /// <summary>
    /// Whether a catalog entry matches a normalized host. A wildcard matches subdomains only, never
    /// the apex, and only on a label boundary — so <c>*.example.com</c> matches
    /// <c>a.example.com</c> and <c>a.b.example.com</c>, but not <c>example.com</c> and not
    /// <c>notexample.com</c>. docs/egress-profiles.md §3.1.
    /// </summary>
    public static bool Matches(string entry, string normalizedHost, bool wildcard)
    {
        if (wildcard)
        {
            return normalizedHost.Length > entry.Length + 1
                && normalizedHost.EndsWith("." + entry, StringComparison.Ordinal);
        }

        return string.Equals(entry, normalizedHost, StringComparison.Ordinal);
    }

    /// <summary>
    /// Splits a catalog entry into its normalized name and whether it is a wildcard. Returns false
    /// for a bare <c>*</c> or a wildcard over a public suffix, which the spec forbids as an
    /// allowlist entry because it is effectively "the whole internet". docs/egress-profiles.md §3.1.
    /// </summary>
    public static bool TryParseEntry(string entry, out string normalized, out bool wildcard)
    {
        normalized = string.Empty;
        wildcard = false;

        if (string.IsNullOrWhiteSpace(entry))
        {
            return false;
        }

        var value = entry.Trim();

        if (value.StartsWith("*.", StringComparison.Ordinal))
        {
            wildcard = true;
            value = value[2..];
        }
        else if (value.Contains('*', StringComparison.Ordinal))
        {
            return false;
        }

        if (!TryNormalize(value, out var name))
        {
            return false;
        }

        normalized = name;
        return true;
    }

    private static bool IsValidLabel(string label) =>
        label.Length is > 0 and <= 63
        && label[0] != '-'
        && label[^1] != '-'
        && label.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');
}
