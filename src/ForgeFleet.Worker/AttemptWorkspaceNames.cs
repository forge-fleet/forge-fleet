using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace ForgeFleet.Worker;

/// <summary>
/// Deterministic Kubernetes object names for one attempt's workspace. The name is derived from the attempt
/// id alone, so a retry, a restart, or a re-claim at a higher epoch converges on the same namespace instead
/// of creating a second one (SPEC §16.8, ADR-0028).
/// </summary>
/// <remarks>
/// The derivation is a pure function so it can be asserted without a cluster. It has three jobs: collapse an
/// arbitrary attempt id into the DNS-1123 label shape Kubernetes requires, keep the result short enough that
/// the derived object names still fit the 63-character limit, and make two different attempt ids map to
/// different names. The third is what the digest is for: sanitizing alone is lossy — <c>attempt_1</c>,
/// <c>attempt-1</c>, and <c>attempt 1</c> all collapse to <c>attempt-1</c>, and any two ids sharing a truncated
/// prefix collide too. A short digest of the full, untruncated id inside the same budget makes the mapping
/// injective in practice, so two runs can never share one namespace (SPEC §17 SEC-02, ADR-0028).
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
    private const string AgentJobSuffix = "-agent";

    /// <summary>The digest suffix length, in hex characters. Eight hex chars is thirty-two bits of the id.</summary>
    private const int DigestLength = 8;

    /// <summary>
    /// The widest lease epoch the Job name reserves room for. A <c>long</c> epoch could be 19 digits, so the epoch is
    /// capped in <see cref="AgentJob"/>: a name that overflowed the DNS-1123 limit would be refused by the API server.
    /// </summary>
    private const int MaxEpochDigits = 9;

    /// <summary>The namespace for an attempt: <c>ws-</c> plus the attempt's label, which carries a digest.</summary>
    public static string Namespace(string attemptId) => NamespacePrefix + Sanitize(attemptId);

    /// <summary>
    /// The agent Job's name. One per attempt per lease epoch: a re-claim at a higher epoch is a new attempt at the same
    /// work and gets a new Job, while a pass within one epoch renders the same name so convergence is a read.
    /// </summary>
    public static string AgentJob(string attemptId, long leaseEpoch)
    {
        // Capped to the digits the suffix budget reserves, so the name cannot outgrow the limit. An epoch larger than this
        // is not a value a lease reaches; clamping keeps the name valid rather than making the API server reject it.
        var epoch = Math.Clamp(leaseEpoch, 0, (long)Math.Pow(10, MaxEpochDigits) - 1);
        return $"{Sanitize(attemptId)}{AgentJobSuffix}-e{epoch.ToString(CultureInfo.InvariantCulture)}";
    }

    /// <summary>The workspace PVC's name. It is never owned by a Job, so it outlives one (SPEC §16.8).</summary>
    public static string WorkspacePvc(string attemptId) => Sanitize(attemptId) + WorkspacePvcSuffix;

    /// <summary>The per-attempt <c>ResourceQuota</c>'s name.</summary>
    public static string ResourceQuota(string attemptId) => Sanitize(attemptId) + QuotaSuffix;

    /// <summary>The per-attempt <c>LimitRange</c>'s name.</summary>
    public static string LimitRange(string attemptId) => Sanitize(attemptId) + LimitRangeSuffix;

    /// <summary>The default-deny NetworkPolicy's name.</summary>
    public static string DefaultDenyPolicy(string attemptId) => Sanitize(attemptId) + DefaultDenySuffix;

    /// <summary>The allow NetworkPolicy's name — configured proxy, Gateway, and DNS peers only.</summary>
    public static string AllowPolicy(string attemptId) => Sanitize(attemptId) + AllowSuffix;

    /// <summary>
    /// A DNS-1123 label for <paramref name="attemptId"/>: lowercased, every run outside <c>[a-z0-9-]</c>
    /// collapsed to one hyphen, trimmed of leading and trailing hyphens, truncated to leave room for the
    /// longest suffix, and suffixed with a digest of the full id so two ids that sanitize alike stay distinct.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="attemptId"/> is blank or has no usable characters.</exception>
    public static string Sanitize(string attemptId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(attemptId);

        var trimmed = InvalidLabelCharacters()
            .Replace(attemptId.Trim().ToLowerInvariant(), "-")
            .Trim('-');

        if (trimmed.Length == 0)
        {
            throw new ArgumentException(
                $"Attempt id '{attemptId}' has no character usable in a DNS-1123 label.",
                nameof(attemptId));
        }

        // The digest is computed over the full, untruncated id, so it distinguishes ids that differ only in
        // the characters sanitizing drops or in a truncated tail. It is always appended — not only when
        // truncation happens — because a lossy collision can occur without truncation (`attempt_1` and
        // `attempt-1`), and a name without it would then be ambiguous (ADR-0028).
        var digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(attemptId)))[..DigestLength];

        // Bounded by the longest name derived from it. The PVC's suffix is the longest fixed part, and the agent Job adds
        // `-agent-e<epoch>`, whose epoch is capped at 9 digits, so the suffix budget is the larger of the two. Sizing only
        // for the PVC left an epoch of 7+ digits over the limit (SPEC §16.7).
        // `-agent-e` is AgentJobSuffix plus the literal 'e' and its hyphen, then the digits.
        var longestSuffix = Math.Max(WorkspacePvcSuffix.Length, AgentJobSuffix.Length + 2 + MaxEpochDigits);
        var budget = MaxNameLength - longestSuffix - DigestLength - 1;
        var slug = trimmed.Length <= budget ? trimmed : trimmed[..budget].TrimEnd('-');

        return string.Create(CultureInfo.InvariantCulture, $"{slug}-{digest}");
    }

    [GeneratedRegex("[^a-z0-9-]+")]
    private static partial Regex InvalidLabelCharacters();
}
