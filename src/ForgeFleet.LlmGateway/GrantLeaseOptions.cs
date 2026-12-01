namespace ForgeFleet.LlmGateway;

/// <summary>
/// How a claimed request slot is kept alive, how quickly a slot lost to a crashed process is
/// recovered, and how long a lapsed slot's budget reservation is held before it is presumed
/// abandoned. The lease is short so a crashed process frees its concurrency slot quickly; the
/// reservation is kept longer, because a request whose lease lapsed may still be running and may
/// still report usage. See ADR-0012, ADR-0017.
/// </summary>
public sealed class GrantLeaseOptions
{
    public const string SectionName = "LlmGateway:Lease";

    /// <summary>
    /// How long a claim survives without a heartbeat. This is the worst-case time a slot lost to a
    /// crashed process blocks the attempt, so it is kept short. A live request extends it.
    /// </summary>
    public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>How often a live request renews its lease. Must leave room for missed beats before <see cref="LeaseDuration"/> elapses.</summary>
    public TimeSpan HeartbeatInterval { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long a claim's budget reservation is held after its lease has passed, before the next
    /// claim on the grant releases it as genuinely abandoned. A lapsed lease stops counting against
    /// the concurrency cap immediately, but the reservation outlives it so a request that was still
    /// running can still charge it when it settles. Must be at least <see cref="LeaseDuration"/> and
    /// at least <see cref="ProviderOptions.TimeoutSeconds"/>, so it covers the longest call that
    /// could still report usage. SPEC §15.2, ADR-0017.
    /// </summary>
    public TimeSpan LapsedHoldDuration { get; set; } = TimeSpan.FromMinutes(15);
}
