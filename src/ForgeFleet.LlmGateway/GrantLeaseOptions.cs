namespace ForgeFleet.LlmGateway;

/// <summary>
/// How a claimed request slot is kept alive and how quickly an abandoned one is recovered. The
/// lease is short so a crashed process frees its slot quickly, and the heartbeat renews it while a
/// request is genuinely running so an honest long request is never killed. See ADR-0012.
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
}
