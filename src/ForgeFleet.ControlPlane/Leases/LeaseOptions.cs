namespace ForgeFleet.ControlPlane.Leases;

/// <summary>
/// How long a granted lease stays in force and how often its holder must renew it. SPEC §19.1 pins
/// the deployed values — heartbeat 15 s, lease 60 s — so a crashed worker costs at most one lease
/// window of lost progress. ADR-0021.
/// </summary>
public sealed class LeaseOptions
{
    public const string SectionName = "ControlPlane:Lease";

    /// <summary>The worst-case time a lease held by a dead worker blocks the run from being reclaimed.</summary>
    public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromSeconds(60);
}
