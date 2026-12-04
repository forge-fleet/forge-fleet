namespace ForgeFleet.Worker;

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

    /// <summary>The Control Plane could not be reached or refused the call, so no work may be taken.</summary>
    public sealed record Unavailable : LeaseAcquisition;
}
