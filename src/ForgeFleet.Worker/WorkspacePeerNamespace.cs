using System.Text.RegularExpressions;

namespace ForgeFleet.Worker;

/// <summary>
/// Whether a configured peer namespace can be rendered as the value of the
/// <c>kubernetes.io/metadata.name</c> label. A namespace name is a DNS-1123 label, and the same value is
/// what the renderer puts in the label selector, so a value the API server would reject must be refused
/// before the template renders rather than at apply time (SPEC §17 SEC-03).
/// </summary>
public static partial class WorkspacePeerNamespace
{
    /// <summary>The DNS-1123 label limit, which a namespace name must satisfy.</summary>
    public const int MaxLength = 63;

    /// <summary>
    /// True when <paramref name="value"/> is a non-empty DNS-1123 label: lower-case alphanumerics and
    /// hyphens, starting and ending alphanumeric, at most <see cref="MaxLength"/> characters. A namespace
    /// name is stricter than a label value, and a peer namespace is a name, not an arbitrary label.
    /// </summary>
    public static bool IsValid(string? value) =>
        value is { Length: > 0 and <= MaxLength } && Dns1123Label().IsMatch(value);

    [GeneratedRegex("^[a-z0-9]([-a-z0-9]*[a-z0-9])?$", RegexOptions.CultureInvariant)]
    private static partial Regex Dns1123Label();
}
