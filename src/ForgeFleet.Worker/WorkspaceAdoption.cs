namespace ForgeFleet.Worker;

/// <summary>
/// Whether an existing namespace may be adopted for this attempt, as a pure decision so "adopt", "refuse" and
/// "correct" are one rule the cluster adapter and a test agree on (SPEC §16.8, §17, ADR-0028).
/// </summary>
/// <remarks>
/// The name carries a digest of the full attempt id, so two attempts should never target the same namespace. This
/// check is the second line of defence: adopting a namespace that belongs to another attempt would take it over,
/// and once a Job exists in it, mix two attempts' data. A namespace that names a different attempt is refused,
/// never rewritten — the fail-closed answer, not a fallback.
/// </remarks>
public sealed record WorkspaceAdoption
{
    /// <summary>The label carrying the full attempt id that the namespace must match before it is adopted.</summary>
    public const string AttemptIdLabel = "forgefleet.io/attempt-id";

    public required AdoptionDecision Decision { get; init; }

    /// <summary>The attempt the existing namespace says it belongs to, when it says anything.</summary>
    public string? ExistingAttemptId { get; init; }

    public static WorkspaceAdoption Decide(
        WorkspaceDesiredState desired,
        IEnumerable<KeyValuePair<string, string>>? existingLabels)
    {
        ArgumentNullException.ThrowIfNull(desired);

        string? existingAttemptId = existingLabels?
            .FirstOrDefault(pair => string.Equals(pair.Key, AttemptIdLabel, StringComparison.Ordinal))
            .Value;

        if (existingAttemptId is null)
        {
            // A namespace with no attempt label is not provably another attempt's — an empty or legacy namespace
            // is corrected to the template rather than refused. The digest makes this the rare case; the
            // label check is what closes the takeover when two names do collide.
            return new WorkspaceAdoption { Decision = AdoptionDecision.Correct };
        }

        return string.Equals(existingAttemptId, desired.Labels[AttemptIdLabel], StringComparison.Ordinal)
            ? new WorkspaceAdoption { Decision = AdoptionDecision.Adopt, ExistingAttemptId = existingAttemptId }
            : new WorkspaceAdoption { Decision = AdoptionDecision.Refuse, ExistingAttemptId = existingAttemptId };
    }
}
