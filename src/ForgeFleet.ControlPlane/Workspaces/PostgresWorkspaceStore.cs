using ForgeFleet.Contracts.Events;
using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.ControlPlane.Persistence;
using Microsoft.EntityFrameworkCore;

namespace ForgeFleet.ControlPlane.Workspaces;

/// <summary>
/// The Worker's workspace lifecycle in PostgreSQL. Each call locks the run row, decides from it, and
/// commits the change with the event that describes it, so two instances cannot both record a namespace
/// and no cleanup step outlives its event (ADR-0011, ADR-0023).
/// </summary>
/// <remarks>
/// The fence is the run's own <see cref="AgentRunRecord.LeaseEpoch"/>, the same value the lease path
/// mints. A workspace is provisioned while a Worker holds the run, and its namespace is deleted after the
/// run is terminal; the Worker presents the epoch it provisioned at on both, so a holder that was
/// superseded cannot record or delete under an epoch the run has moved past (SPEC §11.3).
/// </remarks>
public sealed class PostgresWorkspaceStore(ControlPlaneDbContext db) : IWorkspaceStore
{
    public async Task<RecordWorkspaceResult> RecordAsync(
        long runId,
        string workspaceId,
        long leaseEpoch,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(runId);
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceId);

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        var record = await RowLocks.LockRunAsync(db, runId, cancellationToken);
        if (record is null)
        {
            await transaction.CommitAsync(cancellationToken);
            return new RecordWorkspaceResult.RunNotFound();
        }

        if (leaseEpoch != record.LeaseEpoch)
        {
            await transaction.CommitAsync(cancellationToken);
            return new RecordWorkspaceResult.Fenced();
        }

        // The first name stands. A retry carries the same name and is idempotent; a different name means
        // something already created a namespace for this run, and overwriting it would orphan that one
        // with nothing pointing at it. SPEC §16.8.
        if (record.WorkspaceId is not null)
        {
            await transaction.CommitAsync(cancellationToken);
            return record.WorkspaceId == workspaceId
                ? new RecordWorkspaceResult.Recorded(record.WorkspaceId)
                : new RecordWorkspaceResult.Conflict(record.WorkspaceId);
        }

        record.WorkspaceId = workspaceId;

        // No event: the per-run vocabulary (AgentEventNames) has no name for a namespace being created,
        // and inventing one is a SPEC change. The gap is recorded in ADR-0028 and §27 rather than filled
        // with a name that does not exist (SPEC §16.3, ADR-0023).
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return new RecordWorkspaceResult.Recorded(workspaceId);
    }

    public async Task<ReportCleanupResult> ReportCleanupAsync(
        long runId,
        CleanupStatus status,
        long leaseEpoch,
        string? detail,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(runId);

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        var record = await RowLocks.LockRunAsync(db, runId, cancellationToken);
        if (record is null)
        {
            await transaction.CommitAsync(cancellationToken);
            return new ReportCleanupResult.RunNotFound();
        }

        if (leaseEpoch != record.LeaseEpoch)
        {
            await transaction.CommitAsync(cancellationToken);
            return new ReportCleanupResult.Fenced();
        }

        if (record.WorkspaceId is null)
        {
            // Nothing was provisioned, so there is no namespace to reclaim; the Control Plane already
            // records that run's cleanup itself. A Worker claiming otherwise is refused. SPEC §11.2.
            await transaction.CommitAsync(cancellationToken);
            return new ReportCleanupResult.NoWorkspace();
        }

        if (record.State is not AgentRunState.Finished)
        {
            // A live run's namespace is not reclaimed until the platform ends it; releasing resources
            // under a run that may still be working is the failure the deadline reconciler prevents.
            // SPEC §16.8.
            await transaction.CommitAsync(cancellationToken);
            return new ReportCleanupResult.NotFinished();
        }

        var run = record.ToDomain();
        if (!run.TryAdvanceCleanup(status, now))
        {
            await transaction.CommitAsync(cancellationToken);
            return new ReportCleanupResult.TransitionRefused(record.CleanupStatus);
        }

        record.CleanupStatus = run.CleanupStatus;
        record.CleanupCompletedAt = run.CleanupCompletedAt;

        // `CleanupCompleted` is emitted only for the step that actually completed the reclaim. `InProgress`
        // starts the reclaim and `Failed` records a retry; both are real state changes but neither is a
        // completion, and emitting `CleanupCompleted` for them would tell a consumer filtering that name that
        // a namespace was deleted when it was not. The status change is committed either way; only the event is
        // conditional. SPEC §11.2, §16.11, LC-13.
        if (run.CleanupStatus is CleanupStatus.Succeeded)
        {
            var sequence = await AgentEventLog.NextSequenceAsync(db, runId, cancellationToken);
            AgentEventLog.Append(
                db,
                runId,
                sequence,
                AgentEventNames.CleanupCompleted,
                AgentEventSource.Observed,
                now,
                new
                {
                    runId,
                    attemptId = record.AttemptId,
                    workspaceId = record.WorkspaceId,
                    cleanupStatus = run.CleanupStatus.ToString(),
                    detail,
                });
        }

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return new ReportCleanupResult.Recorded(run.CleanupStatus);
    }

    public async Task<IReadOnlyList<WorkspaceCleanupCandidate>> PendingCleanupAsync(
        int maxCandidates,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCandidates, 1);

        // A provisioned run whose namespace is not yet confirmed deleted. Failed is included because the
        // Worker retries it; InProgress is included because a Worker that crashed mid-delete left it there
        // and the operation is idempotent (LC-13).
        var rows = await db.AgentRuns
            .AsNoTracking()
            .Where(r => r.State == AgentRunState.Finished
                && r.WorkspaceId != null
                && (r.CleanupStatus == CleanupStatus.Pending
                    || r.CleanupStatus == CleanupStatus.InProgress
                    || r.CleanupStatus == CleanupStatus.Failed))
            .OrderBy(r => r.FinishedAt)
            .ThenBy(r => r.RunId)
            .Take(maxCandidates)
            .Select(r => new { r.RunId, r.AttemptId, r.WorkspaceId, r.LeaseEpoch })
            .ToListAsync(cancellationToken);

        // The query already filters WorkspaceId to non-null in SQL, which EF cannot carry into the
        // projection's type. Checking it here is what lets the candidate hold a non-nullable name
        // without a null-forgiving operator; it drops nothing the SQL did not already exclude.
        var candidates = new List<WorkspaceCleanupCandidate>(rows.Count);
        foreach (var row in rows)
        {
            if (row.WorkspaceId is { } workspaceId)
            {
                candidates.Add(new WorkspaceCleanupCandidate(row.RunId, row.AttemptId, workspaceId, row.LeaseEpoch));
            }
        }

        return candidates;
    }
}
