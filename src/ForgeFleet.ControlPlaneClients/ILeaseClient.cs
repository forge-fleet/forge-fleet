namespace ForgeFleet.ControlPlaneClients;

/// <summary>
/// The lease operations the Worker performs, as the loop needs them. An interface so the loop's
/// fail-closed and shutdown behaviour can be tested without a Control Plane process, while the real
/// implementation is <see cref="ControlPlaneLeaseClient"/>. SPEC §11.3.
/// </summary>
public interface ILeaseClient
{
    Task<LeaseAcquisition> ClaimAsync(CancellationToken cancellationToken);

    Task<(LeaseCallOutcome Outcome, DateTimeOffset? ExpiresAt)> HeartbeatAsync(
        WorkerLease lease,
        CancellationToken cancellationToken);

    /// <summary>Gives a lease up. Called on shutdown with <see cref="CancellationToken.None"/>.</summary>
    Task<bool> ReleaseAsync(WorkerLease lease, CancellationToken cancellationToken);
}
