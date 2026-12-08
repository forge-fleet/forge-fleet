namespace ForgeFleet.ControlPlane.Authorization;

/// <summary>
/// The capability names this build enforces as named authorization policies, so a caller names a
/// capability rather than each endpoint re-deriving one. The value is the policy name and the claim
/// value, so the token vocabulary and the authorization vocabulary cannot drift apart.
/// </summary>
/// <remarks>
/// The five command capabilities are the separate decisions SPEC §9.1 names (ADR-0031). <c>workers</c>
/// is not one of them: SPEC §9.1 names no capability for a platform-wide read, so it is created by
/// ADR-0033 for the worker registry. <c>tasks</c> is also not one of them: task intake is a write of its
/// own, created by this change for SPEC §11.1. Do not look for either in §9.1.
/// </remarks>
public static class ControlPlaneCapabilities
{
    public const string Budget = "budget";
    public const string Kill = "kill";
    public const string Steer = "steer";
    public const string Checkpoint = "checkpoint";
    public const string Finalize = "finalize";

    /// <summary>
    /// Reading the worker registry. A worker belongs to no project (SPEC §10), so this is a platform-wide
    /// read rather than a command capability, and the Owner role of SPEC §9 is the one that holds it.
    /// A token without it is refused <c>403</c>, so an unclassifiable caller does not see the fleet.
    /// ADR-0033.
    /// </summary>
    public const string Workers = "workers";

    /// <summary>
    /// Scraping <c>/metrics</c>. Every counter is platform-wide — runs by state, deliveries, lease ends, the
    /// event total — because a run belongs to a project but a count of runs does not. SPEC §19.2's "no public
    /// API without auth/TLS" therefore governs it: an unauthenticated scrape is <c>401</c>, and an
    /// authenticated caller without this capability is <c>403</c>, exactly as ADR-0033 decided for the worker
    /// registry. ADR-0037.
    /// </summary>
    public const string Metrics = "metrics";

    /// <summary>
    /// Writing a task's requirements: creating one, or appending a revision that replaces its instruction
    /// and repository binding. Both mint or change the durable work item a run later executes, so one
    /// authority covers both rather than letting a token change what an agent was told without the
    /// capability that would let it say that in the first place. It is an authority of its own, not one of
    /// the five command capabilities. A token without it is refused <c>403</c> and the refusal is audited.
    /// SPEC §9.1, §11.1, ADR-0031, ADR-0034.
    /// </summary>
    public const string Tasks = "tasks";

    /// <summary>Every capability this build enforces, and therefore every policy it registers.</summary>
    public static IReadOnlyList<string> All { get; } = [Budget, Kill, Steer, Checkpoint, Finalize, Workers, Metrics, Tasks];
}
