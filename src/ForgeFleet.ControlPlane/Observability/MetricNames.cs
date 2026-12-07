namespace ForgeFleet.ControlPlane.Observability;

using ForgeFleet.Contracts.Observability;

/// <summary>
/// The metric names, their Prometheus type, and their help text, in one place. A name and its type are a
/// contract with whatever scrapes <c>/metrics</c>, so they are constants here rather than strings assembled
/// at the call site, and <c>docs/observability.md</c> documents the same list. SPEC §16.11, §19.2.
/// </summary>
public static class MetricNames
{
    /// <summary>Runs currently in each state of SPEC §11.2, labelled by <see cref="ObservabilityAttributes.State"/>.</summary>
    public const string Runs = "forgefleet_control_plane_runs";

    /// <summary>
    /// Age in seconds of the oldest <c>Pending</c> run (not an exact wait: a requeue keeps <c>CreatedAt</c>), or 0
    /// when the queue is empty. SPEC §19.2.
    /// </summary>
    public const string QueueAge = "forgefleet_control_plane_queue_age_seconds";

    /// <summary>
    /// Commands by their latest-epoch delivery status, labelled by
    /// <see cref="ObservabilityAttributes.DeliveryStatus"/>. Counts commands, not delivery rows: a command
    /// handed over in two epochs is one series, at the latest epoch's status. SPEC §12.3, ADR-0036.
    /// </summary>
    public const string CommandDeliveries = "forgefleet_control_plane_command_deliveries";

    /// <summary>
    /// Leases that have ended, labelled by <see cref="ObservabilityAttributes.LeaseEndReason"/>: an expiry the
    /// platform noticed versus a release the holder asked for. SPEC §19.2.
    /// </summary>
    public const string LeaseEnds = "forgefleet_control_plane_lease_ends_total";

    /// <summary>
    /// Finished runs by <see cref="ObservabilityAttributes.CleanupStatus"/>. A run whose cleanup never
    /// finished stays in <c>Pending</c>/<c>InProgress</c>/<c>Failed</c> here instead of being counted as done.
    /// </summary>
    public const string CleanupStatuses = "forgefleet_control_plane_cleanup_status";

    /// <summary>
    /// Seconds between a run finishing and its cleanup completing, as a cumulative histogram bucketed by
    /// <c>le</c>. Every bucket and <c>_count</c> is always rendered, so "nothing measured yet" is
    /// <c>_count 0</c>, never an absent family — and an unfinished reclaim is in no bucket, never counted as
    /// <c>0</c> seconds. It is bucketed rather than labelled by run id because <c>agent_runs</c> is never
    /// deleted and a per-run series would grow without bound. SPEC §19.2, LC-13, ADR-0037.
    /// </summary>
    public const string CleanupLag = "forgefleet_control_plane_cleanup_lag_seconds";

    /// <summary>
    /// Every event row the durable log holds — the window-independent total SPEC §16.11 needs. A gauge, not a
    /// counter: event retention (#54) may delete rows, so the value can fall, and a <c>_total</c> name would
    /// make every rate over it wrong.
    /// </summary>
    public const string EventsRecorded = "forgefleet_control_plane_events_recorded";
}
