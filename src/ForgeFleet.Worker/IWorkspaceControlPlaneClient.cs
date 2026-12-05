using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.Worker;

/// <summary>
/// The workspace lifecycle calls the Worker makes, as the reconciler needs them: record the namespace it
/// created, report one cleanup step, and list what still needs reclaiming. An interface so the reconciler's
/// decisions are testable without a Control Plane process, while the real implementation is
/// <see cref="ControlPlaneWorkspaceClient"/>. SPEC §11.2, §16.8, LC-13.
/// </summary>
public interface IWorkspaceControlPlaneClient
{
    /// <summary>Records the namespace created for <paramref name="runId"/> at <paramref name="leaseEpoch"/>.</summary>
    /// <returns>Whether the record was accepted. A refusal is not retried into a guess.</returns>
    Task<bool> RecordWorkspaceAsync(string runId, string workspaceId, long leaseEpoch, CancellationToken cancellationToken);

    /// <summary>Reports one cleanup step. Returns whether the Control Plane recorded it.</summary>
    Task<bool> ReportCleanupAsync(
        string runId,
        CleanupStatus status,
        long leaseEpoch,
        string? detail,
        CancellationToken cancellationToken);

    /// <summary>The runs whose namespaces still need deleting, or an empty list when unreachable.</summary>
    Task<IReadOnlyList<WorkspaceCleanupWork>> PendingCleanupAsync(CancellationToken cancellationToken);
}
