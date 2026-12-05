using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.Worker.Tests;

/// <summary>
/// A scripted workspace lifecycle API. Records what the Worker reported so a test can assert the order of
/// <c>InProgress</c>, <c>Succeeded</c>, and the delete, and how a refusal or an outage leaves the loop.
/// </summary>
public sealed class FakeWorkspaceControlPlaneClient : IWorkspaceControlPlaneClient
{
    public List<(string RunId, string WorkspaceId, long LeaseEpoch)> Recorded { get; } = [];

    public List<(string RunId, CleanupStatus Status, string? Detail)> Reports { get; } = [];

    /// <summary>Set false to model a Control Plane that did not record the workspace.</summary>
    public bool RecordSucceeds { get; set; } = true;

    /// <summary>Set false to model a cleanup report the Control Plane did not record.</summary>
    public bool ReportSucceeds { get; set; } = true;

    public List<WorkspaceCleanupWork> Pending { get; } = [];

    public int PendingCalls { get; private set; }

    public Task<bool> RecordWorkspaceAsync(
        string runId,
        string workspaceId,
        long leaseEpoch,
        CancellationToken cancellationToken)
    {
        if (RecordSucceeds)
        {
            Recorded.Add((runId, workspaceId, leaseEpoch));
        }

        return Task.FromResult(RecordSucceeds);
    }

    public Task<bool> ReportCleanupAsync(
        string runId,
        CleanupStatus status,
        long leaseEpoch,
        string? detail,
        CancellationToken cancellationToken)
    {
        if (ReportSucceeds)
        {
            Reports.Add((runId, status, detail));
        }

        return Task.FromResult(ReportSucceeds);
    }

    public Task<IReadOnlyList<WorkspaceCleanupWork>> PendingCleanupAsync(CancellationToken cancellationToken)
    {
        PendingCalls++;
        return Task.FromResult<IReadOnlyList<WorkspaceCleanupWork>>(Pending);
    }
}
