using ForgeFleet.Contracts.Events;
using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.ControlPlane.Persistence;
using Microsoft.EntityFrameworkCore;

namespace ForgeFleet.ControlPlane.Leases;

/// <summary>
/// Records the runtime's finish report in PostgreSQL. The transaction locks the run then its lease — the order
/// every lease-scoped write uses — so a report cannot race a claim, heartbeat, command pull, or the deadline
/// reconciler for the same run. The transition and its <c>RunFinished</c> event commit together. SPEC §11.2,
/// §11.4, §11.3, ADR-0023.
/// </summary>
/// <remarks>
/// A repeat is answered from the row without writing: a report that was already applied must not append a second
/// <c>RunFinished</c>. Only a run that reached <c>Finished</c> through this report and carries the same outcome is
/// treated as a repeat; a run the platform ended for another reason keeps the state and outcome it decided.
/// </remarks>
public sealed class PostgresRunFinishStore(
    ControlPlaneDbContext db,
    ILogger<PostgresRunFinishStore> logger) : IRunFinishStore
{
    public async Task<RunFinishResult> ReportFinishedAsync(
        string workerId,
        long runId,
        long leaseId,
        long leaseEpoch,
        AgentRunOutcome outcome,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workerId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(runId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(leaseId);

        try
        {
            return await ReportOnceAsync(workerId, runId, leaseId, leaseEpoch, outcome, now, cancellationToken);
        }
        catch (DbUpdateException ex) when (AgentEventLog.IsSequenceCollision(ex))
        {
            // The event's per-run sequence lost a race with another writer. The transaction rolled back, so
            // retry once: the retry re-reads the row, recomputes the sequence, and becomes a no-op if the first
            // attempt actually committed. ADR-0023.
            db.ChangeTracker.Clear();
            if (logger.IsEnabled(LogLevel.Debug))
            {
                logger.LogDebug(ex, "Retrying the run-finish report for {RunId} after a sequence collision.", runId);
            }

            return await ReportOnceAsync(workerId, runId, leaseId, leaseEpoch, outcome, now, cancellationToken);
        }
    }

    private async Task<RunFinishResult> ReportOnceAsync(
        string workerId,
        long runId,
        long leaseId,
        long leaseEpoch,
        AgentRunOutcome outcome,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        var record = await RowLocks.LockRunAsync(db, runId, cancellationToken);
        if (record is null)
        {
            await transaction.CommitAsync(cancellationToken);
            return new RunFinishResult.RunNotFound();
        }

        var leaseRecord = await RowLocks.LockLeaseAsync(db, leaseId, cancellationToken);
        if (leaseRecord is null || leaseRecord.RunId != runId)
        {
            await transaction.CommitAsync(cancellationToken);
            return new RunFinishResult.Refused(LeaseFence.Lapsed);
        }

        var fence = leaseRecord.ToDomain().CheckWrite(record.LeaseEpoch, workerId, leaseEpoch, now);
        if (fence != LeaseFence.Accepted)
        {
            // A partitioned Supervisor must not finish a run it no longer holds, even if its adapter really did exit.
            await transaction.CommitAsync(cancellationToken);
            return new RunFinishResult.Refused(fence);
        }

        if (record.State == AgentRunState.Finished)
        {
            // A retry of this same report is satisfied by the row it already wrote. A run the platform ended —
            // by deadline, grace, Kill, or Cancel — does not match, because its recorded outcome is not this
            // claim; returning success would pretend the platform adopted a decision it did not make.
            await transaction.CommitAsync(cancellationToken);
            return IsRepeat(record, outcome)
                ? new RunFinishResult.Recorded(record.State, outcome)
                : new RunFinishResult.NotFinishable(record.State);
        }

        var run = record.ToDomain();
        if (!run.TryComplete(outcome, now))
        {
            // Pending/Starting have not begun work; Terminating/Checkpointing are already the platform's decision.
            // An early or late report changes nothing. SPEC §11.2, §11.4.
            await transaction.CommitAsync(cancellationToken);
            return new RunFinishResult.NotFinishable(record.State);
        }

        Save(record, run);

        var sequence = await AgentEventLog.NextSequenceAsync(db, runId, cancellationToken);
        AgentEventLog.Append(
            db,
            runId,
            sequence,
            AgentEventNames.RunFinished,
            AgentEventSource.Observed,
            now,
            new
            {
                runId = run.RunId,
                attemptId = run.AttemptId,
                outcome = run.Outcome?.ToString(),
                state = run.State.ToString(),
                version = run.Version,
                finishedAt = run.FinishedAt,
            });

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return new RunFinishResult.Recorded(run.State, outcome);
    }

    /// <summary>
    /// Whether a finished row is the result of this exact report. A report-finished run has no platform termination
    /// reason and carries the reported outcome. A deadline or grace termination records a reason and a different
    /// outcome; an operator's Kill/Cancel records its own outcome. Neither is a repeat. SPEC §11.2, §11.4.
    /// </summary>
    private static bool IsRepeat(AgentRunRecord record, AgentRunOutcome outcome) =>
        record.TerminationReason is null && record.Outcome == outcome;

    private static void Save(AgentRunRecord record, AgentRun run)
    {
        record.State = run.State;
        record.Outcome = run.Outcome;
        record.Version = run.Version;
        record.LeaseEpoch = run.LeaseEpoch;
        record.StartedAt = run.StartedAt;
        record.FinishedAt = run.FinishedAt;
        record.TerminationReason = run.TerminationReason;
        record.GraceExpiresAt = run.GraceExpiresAt;
    }
}
