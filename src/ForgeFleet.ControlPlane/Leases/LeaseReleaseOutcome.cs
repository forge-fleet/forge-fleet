namespace ForgeFleet.ControlPlane.Leases;

/// <summary>
/// The outcome of releasing a lease. A release is idempotent for the owner — releasing an already
/// ended lease reports <see cref="AlreadyEnded"/> rather than a failure — but a
/// different worker or a stale epoch is still refused. SPEC §11.3.
/// </summary>
public enum LeaseReleaseOutcome
{
    Released,
    AlreadyEnded,
    LeaseNotFound,
    WrongWorker,
    StaleEpoch,
}
