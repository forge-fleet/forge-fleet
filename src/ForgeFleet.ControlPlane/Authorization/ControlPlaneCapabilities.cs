namespace ForgeFleet.ControlPlane.Authorization;

/// <summary>
/// The capability names SPEC §9.1 makes separate policy decisions, so a command type names a
/// capability rather than each endpoint re-deriving one. The value is the policy name and the claim
/// value, so the token vocabulary and the authorization vocabulary cannot drift apart. SPEC §9.1,
/// ADR-0031.
/// </summary>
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

    /// <summary>Every capability this build enforces, and therefore every policy it registers.</summary>
    public static IReadOnlyList<string> All { get; } = [Budget, Kill, Steer, Checkpoint, Finalize, Workers];
}
