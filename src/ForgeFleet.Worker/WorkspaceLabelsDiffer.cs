namespace ForgeFleet.Worker;

/// <summary>
/// Whether a namespace's labels differ from the template's, as a pure decision so "converge" and "already
/// correct" are one rule the reconciler and a test agree on. A missing label, or one whose value differs, is a
/// correction: a namespace that lost or downgraded a Pod Security label is the silent relaxation the template
/// exists to prevent (SPEC §16.8, §17 SEC-02).
/// </summary>
/// <remarks>
/// Only the template's own keys are compared. A label an operator added is left alone, so the Worker corrects
/// what it owns and does not fight a cluster admin's metadata.
/// </remarks>
public sealed record WorkspaceLabelsDiffer
{
    /// <summary>True when at least one desired label is missing or has a different value on the existing object.</summary>
    public required bool NeedsCorrection { get; init; }

    public static WorkspaceLabelsDiffer From(
        WorkspaceDesiredState desired,
        IEnumerable<KeyValuePair<string, string>>? existingLabels) =>
        FromLabels(desired.Labels, existingLabels);

    private static WorkspaceLabelsDiffer FromLabels(
        IReadOnlyDictionary<string, string> desired,
        IEnumerable<KeyValuePair<string, string>>? existing)
    {
        if (existing is null)
        {
            return new WorkspaceLabelsDiffer { NeedsCorrection = true };
        }

        var present = existing.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);

        foreach (var (key, value) in desired)
        {
            if (!present.TryGetValue(key, out var current) || !string.Equals(current, value, StringComparison.Ordinal))
            {
                return new WorkspaceLabelsDiffer { NeedsCorrection = true };
            }
        }

        return new WorkspaceLabelsDiffer { NeedsCorrection = false };
    }
}
