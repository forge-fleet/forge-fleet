namespace ForgeFleet.ControlPlane.Workspaces;

/// <summary>
/// The persistence boundary for the Worker's workspace lifecycle. The Worker creates the namespace and
/// deletes it; the Control Plane records what the Worker reports so <c>WorkspaceId</c> and
/// <c>CleanupStatus</c> are the platform's own record rather than a second in-memory copy
/// (SPEC §11.2, §16.8).
/// </summary>
/// <remarks>
/// A read-then-write is one call, never a getter plus a setter, for the reason every other store here
/// is operation-shaped: two Control Plane instances must not both decide from one row and overwrite
/// each other's write (ADR-0011). Each method locks the run row it decides from.
/// </remarks>
public interface IWorkspaceStore
{
    /// <summary>
    /// Records the namespace the Worker created for a run, fenced by the run's current epoch. Recording
    /// the same name twice is idempotent; recording a different name for a run that already has one is
    /// <see cref="RecordWorkspaceResult.Conflict"/> so a retry converges rather than duplicating.
    /// SPEC §11.3, §16.8.
    /// </summary>
    Task<RecordWorkspaceResult> RecordAsync(
        string runId,
        string workspaceId,
        long leaseEpoch,
        CancellationToken cancellationToken);

    /// <summary>
    /// Recorded progress of the reclaim. Applied only through <c>CleanupTransitions</c>, and only for a
    /// <c>Finished</c> run that was provisioned. SPEC §11.2, LC-13.
    /// </summary>
    Task<ReportCleanupResult> ReportCleanupAsync(
        string runId,
        ForgeFleet.Contracts.Lifecycle.CleanupStatus status,
        long leaseEpoch,
        string? detail,
        DateTimeOffset now,
        CancellationToken cancellationToken);

    /// <summary>
    /// The finished, provisioned runs whose namespace the Worker still has to delete, oldest first and
    /// bounded, so a Worker that was offline can drain the backlog over several passes. A run whose
    /// cleanup is already <c>Succeeded</c> is not returned. SPEC §11.2, LC-13.
    /// </summary>
    Task<IReadOnlyList<WorkspaceCleanupCandidate>> PendingCleanupAsync(
        int maxCandidates,
        CancellationToken cancellationToken);
}
