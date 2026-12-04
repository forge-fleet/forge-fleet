using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.ControlPlane.Persistence;

/// <summary>
/// The persisted <c>Worker</c> row from SPEC §10. One row per registered worker, refreshed rather than
/// duplicated by a restart, so the identity survives a process that comes back (ADR-0025).
/// </summary>
public sealed class WorkerRecord
{
    public string WorkerId { get; set; } = null!;

    /// <summary>First registration, never moved by a refresh, so "when did this worker appear" survives a restart.</summary>
    public DateTimeOffset RegisteredAt { get; set; }

    public DateTimeOffset LastHeartbeatAt { get; set; }

    public WorkerState State { get; set; }

    /// <summary>
    /// What the worker advertises it can offer. A <c>text[]</c> rather than a delimited string, because
    /// a capability name must not become ambiguous with the separator. Advertised only: nothing selects
    /// work by it yet (SPEC §16.7).
    /// </summary>
    public string[] Capabilities { get; set; } = [];

    /// <summary>Null until an egress policy exists. SPEC §18.</summary>
    public long? EgressPolicyRevision { get; set; }

    /// <summary>
    /// When the worker deregistered, or null while it is registered. Deregistering tombstones rather
    /// than deletes, so a platform <see cref="WorkerState.Unready"/> verdict outlives it and a
    /// subsequent registration cannot lift the gate. A tombstoned row is not registered for readiness
    /// or heartbeat. ADR-0025.
    /// </summary>
    public DateTimeOffset? DeregisteredAt { get; set; }

    public Worker ToDomain() => new()
    {
        WorkerId = WorkerId,
        RegisteredAt = RegisteredAt,
        LastHeartbeatAt = LastHeartbeatAt,
        State = State,
        Capabilities = Capabilities,
        EgressPolicyRevision = EgressPolicyRevision,
    };
}
