namespace ForgeFleet.ControlPlaneClients;

/// <summary>
/// The command operations the Worker performs on the run it leases. An interface so the loop's cursor,
/// redelivery, and fail-closed behaviour can be tested without a Control Plane, while the real
/// implementation is <see cref="ControlPlaneCommandClient"/>. SPEC §16.4.
/// </summary>
public interface ICommandClient
{
    /// <summary>Pulls the next batch after <paramref name="afterSequence"/> on the leased run. SPEC §16.4.</summary>
    Task<CommandPullOutcome> PullAsync(WorkerLease lease, long afterSequence, CancellationToken cancellationToken);

    /// <summary>
    /// Reports what happened to a delivered command under the lease and epoch it was handed over on: received
    /// (<c>Acknowledged</c>), applied by the adapter (<c>Applied</c>), or failed with the adapter's error code.
    /// The caller decides from the adapter's answer, never from a constant. SPEC §12.3, §16.4.
    /// </summary>
    Task<CommandAcknowledgementOutcome> AcknowledgeAsync(
        WorkerLease lease,
        string commandId,
        CommandReport report,
        CancellationToken cancellationToken);
}
