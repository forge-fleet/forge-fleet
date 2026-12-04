namespace ForgeFleet.Contracts.Lifecycle;

/// <summary>
/// Why a worker may or may not be offered new work. One verdict enum rather than a boolean, because
/// the Control Plane has to name the reason in a <c>409</c> and because
/// <see cref="NotRegistered"/> is a fact about what the platform knows, which no <see cref="Worker"/>
/// value can express. SPEC §19, ADR-0025.
/// </summary>
public enum WorkerReadiness
{
    /// <summary>The worker is registered, not draining, and its heartbeat is inside the timeout.</summary>
    Ready,

    /// <summary>No worker row exists for this id, so the platform cannot vouch for the caller at all.</summary>
    NotRegistered,

    /// <summary>The worker asked not to be given new work while it finishes and shuts down.</summary>
    Draining,

    /// <summary>The platform marked the worker unready; a worker never assigns this to itself. SPEC §19.</summary>
    Unready,

    /// <summary>The last heartbeat is at or past the timeout, so the worker may be gone. SPEC §19.1.</summary>
    HeartbeatExpired,
}
