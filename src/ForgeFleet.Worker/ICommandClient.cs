namespace ForgeFleet.Worker;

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
    /// Reports that a command was received (<c>Acknowledged</c>) or that the adapter applied it
    /// (<c>Applied</c>), under the lease and epoch the command was delivered on. SPEC §16.4.
    /// </summary>
    Task<CommandAcknowledgementOutcome> AcknowledgeAsync(
        WorkerLease lease,
        string commandId,
        bool applied,
        CancellationToken cancellationToken);
}
