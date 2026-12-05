using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.ControlPlaneClients;

/// <summary>
/// The outcome of one claim attempt. <see cref="Nothing"/> and <see cref="Unavailable"/> are separate
/// because a worker may idle on an empty queue but must stop taking new work when it cannot reach the
/// Control Plane. SPEC §19 LC-09.
/// </summary>
public abstract record LeaseAcquisition
{
    private LeaseAcquisition()
    {
    }

    public sealed record Acquired(WorkerLease Lease) : LeaseAcquisition;

    public sealed record NothingAvailable : LeaseAcquisition;

    /// <summary>
    /// The Control Plane was unreachable or answered a failure, so no work may be taken. Distinct from
    /// <see cref="NotReady"/>: an outage is a retry, while a readiness refusal is the platform's verdict
    /// and is already recorded by the registration heartbeat. SPEC §19 LC-09, ADR-0025.
    /// </summary>
    public sealed record Unavailable : LeaseAcquisition;

    /// <summary>
    /// The platform refused the claim because this worker may not be given work — draining, unready,
    /// unknown, or stale. The claim gate names why in <see cref="Readiness"/>; the loop re-beats and
    /// waits rather than treating a healthy Control Plane as an outage. SPEC §19, ADR-0025.
    /// </summary>
    public sealed record NotReady(WorkerReadiness Reason) : LeaseAcquisition;
}
