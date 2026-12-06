using System.Collections.Frozen;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace ForgeFleet.Worker;

/// <summary>
/// The labels every object in an attempt namespace carries, as a value the template renders and a test can
/// inspect without Kubernetes types. The set is closed: an owner, the run and attempt, and the Pod Security
/// labels are the only ones the Worker sets, so nothing that came from a request can add a label that changes
/// admission (SPEC §17 SEC-02, ADR-0028).
/// </summary>
/// <remarks>
/// A run or attempt id is bounded at 200 characters by the Control Plane, but a Kubernetes label value is at
/// most 63 and must start and end alphanumeric. The label is therefore a deterministic, bounded derivation of
/// the id, not the id itself: when the sanitized id fits it is used verbatim; when it does not, a digest suffix
/// keeps two long ids from colliding. The full id is not required for a label — the namespace name is derived
/// from the same input, and the Control Plane holds the authoritative pairing — so truncating here loses
/// nothing a query needs and avoids a label the API server would reject.
/// </remarks>
public sealed partial record WorkspaceLabels
{
    /// <summary>The Pod Security level every attempt namespace enforces. Never a value from a request.</summary>
    public const string PodSecurityLevel = "restricted";

    /// <summary>Who owns the object. The label the platform chart also sets, so a cluster-wide query finds both.</summary>
    public const string ManagedBy = "forgefleet";

    private const int MaxLabelValueLength = 63;
    private const int DigestLength = 8;

    public required string RunLabel { get; init; }
    public required string AttemptLabel { get; init; }

    /// <summary>The bounded label values for an attempt, derived deterministically from its identifiers.</summary>
    public static WorkspaceLabels For(long runId, string attemptId) => new()
    {
        RunLabel = LabelValue(runId.ToString(CultureInfo.InvariantCulture), nameof(runId)),
        AttemptLabel = LabelValue(attemptId, nameof(attemptId)),
    };

    /// <summary>The names the namespace carries, as a frozen map so a caller cannot add a key after construction.</summary>
    public FrozenDictionary<string, string> ToDictionary() =>
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["app.kubernetes.io/name"] = "forgefleet-workspace",
            ["app.kubernetes.io/managed-by"] = ManagedBy,
            ["forgefleet.io/run-id"] = RunLabel,
            ["forgefleet.io/attempt-id"] = AttemptLabel,
            // Setting all six together is what makes a downgrade visible rather than silent (SPEC §17 SEC-02).
            ["pod-security.kubernetes.io/enforce"] = PodSecurityLevel,
            ["pod-security.kubernetes.io/enforce-version"] = "latest",
            ["pod-security.kubernetes.io/audit"] = PodSecurityLevel,
            ["pod-security.kubernetes.io/audit-version"] = "latest",
            ["pod-security.kubernetes.io/warn"] = PodSecurityLevel,
            ["pod-security.kubernetes.io/warn-version"] = "latest",
        }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>
    /// A label value for <paramref name="id"/>: lowercased, every run outside <c>[a-z0-9-]</c> collapsed to one
    /// hyphen, trimmed of leading and trailing hyphens, and bounded. A value too long to store keeps a short
    /// digest of the full id so two long ids remain distinct.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="id"/> is blank or has no usable character.</exception>
    private static string LabelValue(string id, string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);

        var replaced = InvalidLabelCharacters().Replace(id.Trim().ToLowerInvariant(), "-").Trim('-');
        if (replaced.Length == 0)
        {
            throw new ArgumentException(
                $"Identifier '{name}' has no character usable in a Kubernetes label value.",
                name);
        }

        // The digest is always appended, over the full untruncated id, for the same reason the namespace name
        // carries one: sanitizing is lossy, so two ids that differ only in a dropped character or a truncated
        // tail would otherwise share a label, and a `forgefleet.io/attempt-id` label that cannot tell two
        // attempts apart is exactly the ambiguity the adopt-refusal in the cluster adapter relies on avoiding.
        // ADR-0028.
        var digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(id)))[..DigestLength];
        var budget = MaxLabelValueLength - DigestLength - 1;
        var slug = replaced.Length <= budget ? replaced : replaced[..budget].TrimEnd('-');
        return string.Create(CultureInfo.InvariantCulture, $"{slug}-{digest}");
    }

    [GeneratedRegex("[^a-z0-9-]+")]
    private static partial Regex InvalidLabelCharacters();
}
