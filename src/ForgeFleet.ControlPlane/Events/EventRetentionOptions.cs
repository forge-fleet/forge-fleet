using ForgeFleet.Contracts.Events;

namespace ForgeFleet.ControlPlane.Events;

/// <summary>
/// How the event-retention sweep is bounded and what it must preserve. The window is policy, not a
/// constant, because how long an operator needs a run's history is a deployment choice. SPEC §19,
/// ADR-0042.
/// </summary>
public sealed class EventRetentionOptions
{
    public const string SectionName = "ControlPlane:EventRetention";

    /// <summary>
    /// Whether this instance sweeps. On in a normal deployment; off in a host whose tests pin event
    /// history and would otherwise have a pass delete it underneath them.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// How long a finished run's event history is kept. The default is 30 days, measured from
    /// <c>agent_runs.FinishedAt</c>: a run that has not finished is never pruned, because its history is
    /// still being written. SPEC §19, ADR-0023, ADR-0042.
    /// </summary>
    public TimeSpan Window { get; set; } = TimeSpan.FromDays(30);

    /// <summary>
    /// How often a pass runs. The window is measured in days, so an hourly sweep is prompt enough and a
    /// tighter loop would only add load. ADR-0042.
    /// </summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromHours(1);

    /// <summary>
    /// The most events one pass deletes. Bounding the pass lets a backlog drain over several sweeps
    /// instead of holding the transaction for minutes; the next pass continues where this one stopped
    /// because candidates are taken in event-id order. ADR-0042.
    /// </summary>
    public int MaxEventsPerPass { get; set; } = 1000;

    /// <summary>
    /// Event types the policy keeps even after their run's retention window. A security or audit event
    /// must not disappear because its run aged out: the default names the one security event this
    /// vocabulary has, <see cref="AgentEventNames.CredentialRevoked"/>. Audit rows live in
    /// <c>audit_events</c>, which this sweep never touches. SPEC §9.1, §16.11, ADR-0042.
    /// </summary>
    public string[] ExemptEventTypes { get; set; } = [AgentEventNames.CredentialRevoked];
}
