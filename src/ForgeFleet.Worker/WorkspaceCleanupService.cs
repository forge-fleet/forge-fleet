using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.Worker;

/// <summary>
/// Reclaims the namespaces of finished runs: deletes one, then records <c>InProgress</c> and
/// <c>Succeeded</c> so <see cref="CleanupStatus"/> reflects a real deletion (SPEC §11.2, LC-13).
/// </summary>
/// <remarks>
/// A failed delete leaves the run <c>Failed</c> and the next pass retries it; the run's <c>Outcome</c> is never
/// touched, which is the separation SPEC §11.2 requires. A delete that the cluster refuses for authority
/// reasons is reported the same way — the Control Plane's cleanup status is not the Worker's readiness, and a
/// later pass with restored privilege can still succeed.
/// </remarks>
public sealed class WorkspaceCleanupService(
    IWorkspaceCluster cluster,
    IWorkspaceControlPlaneClient controlPlane,
    ILogger<WorkspaceCleanupService> logger)
{
    /// <summary>
    /// Deletes and records at most <paramref name="maxRuns"/> finished runs' namespaces. Returns how many
    /// reached <c>Succeeded</c>, so a test can assert the pass drained work without reading logs.
    /// </summary>
    public async Task<int> CleanupAsync(int maxRuns, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxRuns, 1);

        var pending = await controlPlane.PendingCleanupAsync(cancellationToken);
        var reclaimed = 0;

        foreach (var work in pending.Take(maxRuns))
        {
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            if (await ReclaimAsync(work, cancellationToken))
            {
                reclaimed++;
            }
        }

        return reclaimed;
    }

    private async Task<bool> ReclaimAsync(WorkspaceCleanupWork work, CancellationToken cancellationToken)
    {
        // InProgress before the delete, so a crash mid-delete leaves a status a later pass retries rather than
        // a run that looks un-started. The transition is refused when the run is already InProgress, which is
        // the takeover case; either way the delete below is the idempotent operation. SPEC §11.2, LC-13.
        await TryRecordAsync(work, CleanupStatus.InProgress, detail: null, cancellationToken);

        try
        {
            await cluster.DeleteAsync(work.WorkspaceId, cancellationToken);
        }
        catch (WorkspaceAuthorityDeniedException ex)
        {
            logger.LogError(
                ex,
                "The cluster refused to delete namespace {WorkspaceId} for run {RunId}; the run stays Failed and is retried.",
                work.WorkspaceId,
                work.RunId);
            await TryRecordAsync(work, CleanupStatus.Failed, ex.Message, cancellationToken);
            return false;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or k8s.Autorest.HttpOperationException && !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(
                ex,
                "Deleting namespace {WorkspaceId} for run {RunId} failed; the run stays Failed and is retried.",
                work.WorkspaceId,
                work.RunId);
            await TryRecordAsync(work, CleanupStatus.Failed, ex.Message, cancellationToken);
            return false;
        }

        var succeeded = await TryRecordAsync(work, CleanupStatus.Succeeded, detail: null, cancellationToken);
        if (succeeded && logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation(
                "Reclaimed workspace {WorkspaceId} for run {RunId}.",
                work.WorkspaceId,
                work.RunId);
        }

        return succeeded;
    }

    private async Task<bool> TryRecordAsync(
        WorkspaceCleanupWork work,
        CleanupStatus status,
        string? detail,
        CancellationToken cancellationToken) =>
        await controlPlane.ReportCleanupAsync(work.RunId, status, work.LeaseEpoch, detail, cancellationToken);
}
