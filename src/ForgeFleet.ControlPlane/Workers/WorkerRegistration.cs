using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.ControlPlane.Workers;

/// <summary>
/// What a worker asks the platform to record about itself. Deliberately not <see cref="Worker"/>: the
/// row's timestamps and its first-registration instant are the platform's to decide, and a worker that
/// could write them could claim to have been ready longer than it has. SPEC §10, ADR-0025.
/// </summary>
public sealed record WorkerRegistration
{
    /// <summary>
    /// The state the worker asks for. Only <see cref="WorkerState.Ready"/> and
    /// <see cref="WorkerState.Draining"/> are a worker's to choose: <see cref="WorkerState.Unready"/> is
    /// the platform's verdict about the worker, and a worker marking itself ready again after the
    /// platform refused it would defeat the gate (ADR-0025).
    /// </summary>
    public WorkerState State { get; init; } = WorkerState.Ready;

    /// <summary>What the worker can offer. Advertised, never assumed; empty means it advertises nothing.</summary>
    public IReadOnlyList<string> Capabilities { get; init; } = [];

    /// <summary>The egress policy revision the worker has applied, or <see langword="null"/> until one exists.</summary>
    public long? EgressPolicyRevision { get; init; }
}
