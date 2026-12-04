namespace ForgeFleet.ControlPlane.Workers;

/// <summary>
/// How long a registration stays trustworthy without a heartbeat, and therefore how long a crashed
/// Worker keeps being offered work. SPEC §19.1 pins the heartbeat at 15 s; the timeout is several
/// multiples of it so one missed beat is tolerated and a dead process is noticed quickly.
/// </summary>
public sealed class WorkerOptions
{
    public const string SectionName = "ControlPlane:Worker";

    /// <summary>
    /// A worker whose last heartbeat is at or beyond this age is refused a lease. It is the same value
    /// the Worker reads through <c>Worker.IsReadyAt</c>, so both sides agree on "ready" (ADR-0025).
    /// </summary>
    public TimeSpan HeartbeatTimeout { get; set; } = TimeSpan.FromSeconds(45);
}
