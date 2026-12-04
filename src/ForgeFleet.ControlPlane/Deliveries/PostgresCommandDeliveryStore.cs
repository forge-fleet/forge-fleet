using System.Text.Json;
using ForgeFleet.Contracts.Events;
using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.ControlPlane.Persistence;
using Microsoft.EntityFrameworkCore;

namespace ForgeFleet.ControlPlane.Deliveries;

/// <summary>
/// Command delivery in PostgreSQL. Every call is one transaction that locks the run then its lease —
/// the order every lease-scoped write uses — so two polls for one run serialize instead of racing two
/// delivery rows into existence. SPEC §16.4, §11.3, ADR-0022.
/// </summary>
/// <remarks>
/// The pull source is <c>control_plane.commands</c>, filtered by run and by what has already been
/// delivered, not the outbox. The outbox carries every event, not only commands, and its rows are a
/// fan-out log rather than a per-run ordered stream; draining it would mean filtering by event type
/// and reconstructing a cursor the command table already has natively in
/// <see cref="CommandRecord.Sequence"/>. The outbox is still written, so a consumer that wants events
/// is unaffected (ADR-0022).
/// <para>
/// The <see cref="CommandDelivery"/> type owns the transition table; this class only calls
/// <see cref="CommandDelivery.TryAdvance"/> and reports its verdict. A refused advance is a refusal,
/// never a re-derived rule.
/// </para>
/// </remarks>
public sealed class PostgresCommandDeliveryStore(
    ControlPlaneDbContext db,
    ILogger<PostgresCommandDeliveryStore> logger) : ICommandDeliveryStore
{
    public async Task<CommandPullResult> PullAsync(
        CommandPullRequest request,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentOutOfRangeException.ThrowIfLessThan(request.Max, 1);

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        var run = await RowLocks.LockRunAsync(db, request.RunId, cancellationToken);
        var lease = await RowLocks.LockLeaseAsync(db, request.LeaseId, cancellationToken);

        if (run is null || lease is null)
        {
            await transaction.CommitAsync(cancellationToken);
            return new CommandPullResult.Refused(LeaseFence.Lapsed);
        }

        if (!string.Equals(lease.RunId, request.RunId, StringComparison.Ordinal))
        {
            // The lease is real but for another run: a caller that mixes them is refused rather than
            // handed a run it does not hold. SPEC §11.3.
            await transaction.CommitAsync(cancellationToken);
            return new CommandPullResult.Refused(LeaseFence.WrongWorker);
        }

        var fence = lease.ToDomain().CheckWrite(run.LeaseEpoch, request.WorkerId, request.LeaseEpoch, now);
        if (fence != LeaseFence.Accepted)
        {
            // A partitioned worker must not observe commands it no longer owns, so a refused pull
            // returns nothing at all rather than a filtered batch. SPEC §11.3.
            await transaction.CommitAsync(cancellationToken);
            return new CommandPullResult.Refused(fence);
        }

        var candidates = await CandidatesAsync(request, cancellationToken);
        var hasMore = candidates.Count > request.Max;
        if (hasMore)
        {
            candidates.RemoveAt(candidates.Count - 1);
        }

        var delivered = new List<PulledCommand>(Math.Min(candidates.Count, request.Max));
        var nextSequence = request.AfterSequence;

        if (candidates.Count > 0)
        {
            var existing = await ExistingDeliveriesAsync(request, candidates, cancellationToken);

            foreach (var candidate in candidates)
            {
                HandOver(request, candidate, existing, delivered, now);

                // The cursor advances past a command only once this grant has delivered it, so a
                // command that could not be handed over is offered again next poll instead of being
                // skipped forever. SPEC §16.4.
                if (existing.TryGetValue(candidate.CommandId, out var row)
                    && row.LeaseEpoch == request.LeaseEpoch
                    && row.Status == CommandDeliveryStatus.Delivered)
                {
                    nextSequence = candidate.Sequence;
                }
            }
        }

        // The deliveries, their events, and the lock they were decided under share one commit, so a
        // worker never receives a command whose Delivered row was not persisted. SPEC §16.4.
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return new CommandPullResult.Pulled(new CommandBatch(delivered, nextSequence, hasMore));
    }

    public async Task<CommandAcknowledgementResult> AcknowledgeAsync(
        string workerId,
        string runId,
        string commandId,
        CommandAcknowledgementRequest request,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.Status is not { } status)
        {
            throw new ArgumentException("An acknowledgement must name a delivery status.", nameof(request));
        }

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        var run = await RowLocks.LockRunAsync(db, runId, cancellationToken);
        if (run is null)
        {
            await transaction.CommitAsync(cancellationToken);
            return CommandAcknowledgementResult.RunNotFound();
        }

        var lease = await RowLocks.LockLeaseAsync(db, request.LeaseId!, cancellationToken);
        if (lease is null)
        {
            await transaction.CommitAsync(cancellationToken);
            return CommandAcknowledgementResult.Refused(LeaseFence.Lapsed);
        }

        if (!string.Equals(lease.RunId, runId, StringComparison.Ordinal))
        {
            await transaction.CommitAsync(cancellationToken);
            return CommandAcknowledgementResult.Refused(LeaseFence.WrongWorker);
        }

        var fence = lease.ToDomain().CheckWrite(run.LeaseEpoch, workerId, request.LeaseEpoch, now);
        if (fence != LeaseFence.Accepted)
        {
            await transaction.CommitAsync(cancellationToken);
            return CommandAcknowledgementResult.Refused(fence);
        }

        var command = await db.Commands
            .AsNoTracking()
            .FirstOrDefaultAsync(c => c.CommandId == commandId && c.RunId == runId, cancellationToken);

        if (command is null)
        {
            await transaction.CommitAsync(cancellationToken);
            return CommandAcknowledgementResult.CommandNotFound();
        }

        // The row is keyed by the grant's epoch, which CheckWrite just proved is the caller's. A report
        // for a command this grant never received has nothing to advance and is refused rather than
        // creating a row as if it had been delivered. SPEC §16.4.
        var record = await db.CommandDeliveries
            .FirstOrDefaultAsync(
                d => d.CommandId == commandId && d.LeaseEpoch == request.LeaseEpoch,
                cancellationToken);

        if (record is null)
        {
            await transaction.CommitAsync(cancellationToken);
            return CommandAcknowledgementResult.NotDelivered();
        }

        var delivery = record.ToDomain();
        if (!delivery.TryAdvance(status, now, request.Result, request.ErrorCode))
        {
            // The table refused the move: a duplicate report after Applied, or a status not reachable
            // from the current one. Nothing changes and the caller sees the status that stands.
            await transaction.CommitAsync(cancellationToken);
            return CommandAcknowledgementResult.NotAllowed(delivery);
        }

        record.Apply(delivery);
        WriteDeliveryEvent(command.CommandId, command.RunId, command.Sequence, request.LeaseId!, delivery, now);

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return CommandAcknowledgementResult.Recorded(new CommandDeliveryResult(command.ToDomain(), delivery));
    }

    public async Task<CommandInspection?> FindCommandAsync(
        string runId,
        string commandId,
        CancellationToken cancellationToken)
    {
        var command = await db.Commands
            .AsNoTracking()
            .FirstOrDefaultAsync(c => c.CommandId == commandId && c.RunId == runId, cancellationToken);

        if (command is null)
        {
            return null;
        }

        // The latest grant's row is the one that describes the command now; earlier epochs are history.
        var delivery = await db.CommandDeliveries
            .AsNoTracking()
            .Where(d => d.CommandId == commandId)
            .OrderByDescending(d => d.LeaseEpoch)
            .FirstOrDefaultAsync(cancellationToken);

        return new CommandInspection(command.ToDomain(), delivery?.ToDomain());
    }

    private async Task<List<CommandRecord>> CandidatesAsync(
        CommandPullRequest request,
        CancellationToken cancellationToken) =>
        await db.Commands
            .AsNoTracking()
            .Where(c => c.RunId == request.RunId
                && c.Sequence > request.AfterSequence
                // Only an accepted command is deliverable; a rejected one or a submit-time conflict is
                // a decision the worker must not act on. SPEC §9.1, §16.4.
                && c.Status == CommandDeliveryStatus.Accepted
                // A command whose delivery already reached a terminal state needs no further
                // hand-over, in this epoch or any earlier one, so a new holder never repeats it.
                && !db.CommandDeliveries.Any(d => d.CommandId == c.CommandId
                    && (d.Status == CommandDeliveryStatus.Applied
                        || d.Status == CommandDeliveryStatus.Rejected
                        || d.Status == CommandDeliveryStatus.Expired)))
            // One extra row distinguishes "the batch was full" from "that was everything".
            .OrderBy(c => c.Sequence)
            .Take(request.Max + 1)
            .ToListAsync(cancellationToken);

    private async Task<Dictionary<string, CommandDeliveryRecord>> ExistingDeliveriesAsync(
        CommandPullRequest request,
        List<CommandRecord> candidates,
        CancellationToken cancellationToken)
    {
        var commandIds = candidates.Select(c => c.CommandId).ToList();

        return await db.CommandDeliveries
            .Where(d => d.LeaseEpoch == request.LeaseEpoch && commandIds.Contains(d.CommandId))
            .ToDictionaryAsync(d => d.CommandId, cancellationToken);
    }

    /// <summary>
    /// Hands one candidate over, or records why it cannot be. An expired command is marked
    /// <c>Expired</c> and never enters the batch, so the submitter's window is enforced rather than
    /// decorative. SPEC §16.4.
    /// </summary>
    /// <remarks>
    /// Synchronous by design: it mutates tracked entities and stages an outbox row, and the single
    /// <c>SaveChangesAsync</c> at the end of <see cref="PullAsync"/> is what commits them. An
    /// <c>async</c> signature here would promise I/O that never happens, and would force a
    /// <see cref="CancellationToken"/> the method has no use for.
    /// </remarks>
    private void HandOver(
        CommandPullRequest request,
        CommandRecord candidate,
        Dictionary<string, CommandDeliveryRecord> existing,
        List<PulledCommand> delivered,
        DateTimeOffset now)
    {
        var command = candidate.ToDomain();
        existing.TryGetValue(candidate.CommandId, out var record);

        if (record is null)
        {
            record = new CommandDeliveryRecord
            {
                CommandId = candidate.CommandId,
                RunId = candidate.RunId,
                LeaseEpoch = request.LeaseEpoch,
                Status = CommandDeliveryStatus.Accepted,
                Attempt = 0,
            };

            db.CommandDeliveries.Add(record);
            existing[candidate.CommandId] = record;
        }

        var delivery = record.ToDomain();

        // The submitter's window is enforced on every hand-over, not only the first. A command past
        // its ExpiresAt is reported Expired and never delivered again, so a window cannot be outlived
        // by a redelivery loop. SPEC §16.4.
        if (command.IsExpired(now))
        {
            if (delivery.TryAdvance(CommandDeliveryStatus.Expired, now))
            {
                record.Apply(delivery);
                WriteDeliveryEvent(candidate.CommandId, candidate.RunId, candidate.Sequence, request.LeaseId, delivery, now);
            }

            return;
        }

        // Delivered-to-Delivered is the retry: the same row is handed over again and Attempt counts
        // it, which is the at-least-once behaviour SPEC §16.4 names and never exactly-once. A row in a
        // state no hand-over may leave — Acknowledged, which the worker already has and owes an
        // outcome for — is skipped rather than forced.
        if (!delivery.TryAdvance(CommandDeliveryStatus.Delivered, now))
        {
            return;
        }

        record.Apply(delivery);
        WriteDeliveryEvent(candidate.CommandId, candidate.RunId, candidate.Sequence, request.LeaseId, delivery, now);
        delivered.Add(new PulledCommand(command, delivery));
    }

    /// <summary>
    /// Writes the event for one delivery transition in the same transaction as the row. Only the
    /// transitions with a name in <see cref="AgentEventNames"/> emit: <c>Delivered</c>,
    /// <c>Applied</c>, and <c>Failed</c>. <c>Acknowledged</c> has no core event name in SPEC §16.11 and
    /// is observed through inspection; <c>Expired</c> is reported as <c>CommandFailed</c> with its
    /// status in the payload, because the vocabulary defines no <c>CommandExpired</c>. ADR-0022.
    /// </summary>
    private void WriteDeliveryEvent(
        string commandId,
        string runId,
        long sequence,
        string leaseId,
        CommandDelivery delivery,
        DateTimeOffset now)
    {
        var (eventType, status) = delivery.Status switch
        {
            CommandDeliveryStatus.Delivered => (AgentEventNames.CommandDelivered, "Delivered"),
            CommandDeliveryStatus.Applied => (AgentEventNames.CommandApplied, "Applied"),
            CommandDeliveryStatus.Failed => (AgentEventNames.CommandFailed, "Failed"),
            CommandDeliveryStatus.Expired => (AgentEventNames.CommandFailed, "Expired"),
            _ => (null, string.Empty),
        };

        if (eventType is null)
        {
            return;
        }

        db.Outbox.Add(new OutboxMessage
        {
            RunId = runId,
            EventType = eventType,
            PayloadJson = JsonSerializer.Serialize(new
            {
                commandId,
                runId,
                sequence,
                leaseId,
                leaseEpoch = delivery.LeaseEpoch,
                status,
                attempt = delivery.Attempt,
                result = delivery.Result,
                errorCode = delivery.ErrorCode,
            }),
            OccurredAt = now,
        });

        if (logger.IsEnabled(LogLevel.Debug))
        {
            logger.LogDebug(
                "Command {CommandId} on run {RunId} reached delivery status {Status} at epoch {LeaseEpoch}.",
                commandId,
                runId,
                delivery.Status,
                delivery.LeaseEpoch);
        }
    }
}
