using System.Text.RegularExpressions;

namespace ForgeFleet.Worker;

/// <summary>
/// Deterministic Kubernetes object names for one attempt's workspace. The name is derived from the attempt
/// id alone, so a retry, a restart, or a re-claim at a higher epoch converges on the same namespace instead
/// of creating a second one (SPEC §16.8, ADR-0028).
/// </summary>
/// <remarks>
/// The derivation is a pure function so it can be asserted without a cluster. It has two jobs: collapse an
/// arbitrary attempt id into the DNS-1123 label shape Kubernetes requires, and keep the result short enough
/// that the derived object names (namespace + <c>-workspace</c>) still fit the 63-character limit. The
/// attempt id itself is not recoverable from the name — the namespace's labels carry the full id — so the
/// name is a stable handle, not an identity.
/// </remarks>
public static partial class AttemptWorkspaceNames
{
    /// <summary>The DNS-1123 label limit, which a namespace name and a PVC name must each satisfy.</summary>
    public const int MaxNameLength = 63;

    private const string NamespacePrefix = "ws-";
    private const string WorkspacePvcSuffix = "-workspace-pvc";
    private const string QuotaSuffix = "-quota";
    private const string LimitRangeSuffix = "-limits";
    private const string DefaultDenySuffix = "-default-deny";
    private const string AllowSuffix = "-allow";

    /// <summary>The namespace for an attempt: <c>ws-</c> plus the attempt id, sanitized and bounded.</summary>
    public static string Namespace(string attemptId) => NamespacePrefix + Sanitize(attemptId);

    /// <summary>The workspace PVC's name. It is never owned by a Job, so it outlives one (SPEC §16.8).</summary>
    public static string WorkspacePvc(string attemptId) => Sanitize(attemptId) + WorkspacePvcSuffix;

    /// <summary>The per-attempt <c>ResourceQuota</c>'s name.</summary>
    public static string ResourceQuota(string attemptId) => Sanitize(attemptId) + QuotaSuffix;

    /// <summary>The per-attempt <c>LimitRange</c>'s name.</summary>
    public static string LimitRange(string attemptId) => Sanitize(attemptId) + LimitRangeSuffix;

    /// <summary>The default-deny NetworkPolicy's name.</summary>
    public static string DefaultDenyPolicy(string attemptId) => Sanitize(attemptId) + DefaultDenySuffix;

    /// <summary>The allow NetworkPolicy's name — proxy and DNS only.</summary>
    public static string AllowPolicy(string attemptId) => Sanitize(attemptId) + AllowSuffix;

    /// <summary>
    /// Trims, lowercases, replaces every run of characters outside <c>[a-z0-9-]</c> with one hyphen, and
    /// bounds the length. A leading or trailing hyphen is stripped because a DNS-1123 label must start and
    /// end alphanumeric. A name that sanitizes to empty is refused: an empty label is a caller bug, not
    /// something to paper over with a placeholder that would collide for every such id.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="attemptId"/> is blank or has no usable characters.</exception>
    public static string Sanitize(string attemptId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(attemptId);

        var lowered = attemptId.Trim().ToLowerInvariant();
        var replaced = InvalidLabelCharacters().Replace(lowered, "-");
        var trimmed = replaced.Trim('-');

        if (trimmed.Length == 0)
        {
            throw new ArgumentException(
                $"Attempt id '{attemptId}' has no character usable in a DNS-1123 label.",
                nameof(attemptId));
        }

        // Bounded by the longest name derived from it — the PVC's, which is the bare label plus its
        // suffix — so every derived name still fits the DNS-1123 limit.
        var budget = MaxNameLength - WorkspacePvcSuffix.Length;
        var bounded = trimmed.Length <= budget ? trimmed : trimmed[..budget].TrimEnd('-');

        if (bounded.Length == 0)
        {
            throw new ArgumentException($"Attempt id '{attemptId}' cannot form a non-empty label.", nameof(attemptId));
        }

        return bounded;
    }

    [GeneratedRegex("[^a-z0-9-]+")]
    private static partial Regex InvalidLabelCharacters();
}
