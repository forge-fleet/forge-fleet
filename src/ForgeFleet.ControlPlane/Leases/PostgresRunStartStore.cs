using ForgeFleet.Contracts.Events;
using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.ControlPlane.Persistence;
using Microsoft.EntityFrameworkCore;

namespace ForgeFleet.ControlPlane.Leases;

/// <summary>
/// Records the runtime's start report in PostgreSQL. The transaction locks the run then its lease — the order
/// every lease-scoped write uses — so a report cannot race a claim, a heartbeat, or a command pull for the same
/// run. <c>Starting → Running</c> moves only through <see cref="AgentRun.TryTransition"/>, so the state machine,
/// not this class, decides whether the edge is legal. SPEC §11.2, §11.3, ADR-0021.
/// </summary>
/// <remarks>
/// No <c>AgentEvent</c> is appended. The per-run vocabulary in <see cref="AgentEventNames"/> has no name for "the
/// runtime started", and inventing one would be the silent substitution SPEC §16.3 forbids; the gap is recorded
/// in ADR-0029 and §27 instead, exactly as the <c>Starting → Pending</c> requeue and workspace adoption are.
/// </remarks>
public sealed class PostgresRunStartStore(
    ControlPlaneDbContext db,
    ILogger<PostgresRunStartStore> logger) : IRunStartStore
{
    public async Task<RunStartResult> ReportRunningAsync(
        string workerId,
        string runId,
        string leaseId,
        long leaseEpoch,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workerId);
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        ArgumentException.ThrowIfNullOrWhiteSpace(leaseId);

        try
        {
            return await ReportOnceAsync(workerId, runId, leaseId, leaseEpoch, now, cancellationToken);
        }
        catch (DbUpdateException ex) when (AgentEventLog.IsSequenceCollision(ex))
        {
            // Nothing in this method appends to the stream, so this collision would mean another writer is
            // moving the same run. Retrying once re-reads the row and returns its current state, which is the
            // idempotent answer either way. ADR-0023.
            db.ChangeTracker.Clear();
            if (logger.IsEnabled(LogLevel.Debug))
            {
                logger.LogDebug(ex, "Retrying the run-start report for {RunId} after a sequence collision.", runId);
            }

            return await ReportOnceAsync(workerId, runId, leaseId, leaseEpoch, now, cancellationToken);
        }
    }

    private async Task<RunStartResult> ReportOnceAsync(
        string workerId,
        string runId,
        string leaseId,
        long leaseEpoch,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        var record = await RowLocks.LockRunAsync(db, runId, cancellationToken);
        if (record is null)
        {
            await transaction.CommitAsync(cancellationToken);
            return new RunStartResult.RunNotFound();
        }

        var leaseRecord = await RowLocks.LockLeaseAsync(db, leaseId, cancellationToken);
        if (leaseRecord is null || !string.Equals(leaseRecord.RunId, runId, StringComparison.Ordinal))
        {
            await transaction.CommitAsync(cancellationToken);
            return new RunStartResult.Refused(LeaseFence.Lapsed);
        }

        var fence = leaseRecord.ToDomain().CheckWrite(record.LeaseEpoch, workerId, leaseEpoch, now);
        if (fence != LeaseFence.Accepted)
        {
            // A partitioned Survivor must not move a run it no longer holds, and a lapsed lease is already
            // outside the epoch that could report it. SPEC §11.3.
            await transaction.CommitAsync(cancellationToken);
            return new RunStartResult.Refused(fence);
        }

        // Already started, by this report or an earlier retry: accepted and unchanged, so an unconfirmed answer is safe
        // to repeat. `StartedAt` is the proof it started — a run the reconciler moved Starting -> Terminating before any
        // start has no `StartedAt`, so its live lease still passes the fence but its report is not this holder's to
        // satisfy. Treating that as a repeat would let the Supervisor keep an agent running on a run the platform has
        // already ended. SPEC §11.2, ADR-0027.
        if (record.State != AgentRunState.Starting)
        {
            await transaction.CommitAsync(cancellationToken);
            return CanAcceptRepeat(record)
                ? new RunStartResult.Recorded(record.State)
                : new RunStartResult.NotStartable(record.State);
        }

        var run = record.ToDomain();
        if (!run.TryTransition(AgentRunState.Running, now))
        {
            await transaction.CommitAsync(cancellationToken);
            return new RunStartResult.NotStartable(record.State);
        }

        record.State = run.State;
        record.Version = run.Version;
        record.StartedAt = run.StartedAt;

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return new RunStartResult.Recorded(run.State);
    }

    /// <summary>
    /// Whether a repeat start report may be answered with success. The run must actually have started (it has a
    /// <c>StartedAt</c>) and must not be back in a pre-start state — <c>Pending</c> is a requeued run, and a record with
    /// no <c>StartedAt</c> was never moved by a start. <c>Starting</c> never reaches here; it takes the transition above.
    /// SPEC §11.2.
    /// </summary>
    private static bool CanAcceptRepeat(AgentRunRecord record) =>
        record.StartedAt is not null && record.State is not (AgentRunState.Pending or AgentRunState.Starting);
}
