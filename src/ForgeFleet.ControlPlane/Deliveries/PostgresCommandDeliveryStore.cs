using ForgeFleet.Contracts.Events;
using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.Contracts.Llm;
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
/// delivered, not the event log. The event log carries every event, not only commands, and its rows
/// are a per-run history rather than a queue of work; draining it would mean filtering by event type
/// and reconstructing a cursor the command table already has natively in
/// <see cref="CommandRecord.Sequence"/>. The event log is still written, so a consumer that wants
/// history is unaffected (ADR-0022, ADR-0023).
/// <para>
/// The <see cref="CommandDelivery"/> type owns the transition table; this class only calls
/// <see cref="CommandDelivery.TryAdvance"/> and reports its verdict. A refused advance is a refusal,
/// never a re-derived rule.
/// </para>
/// </remarks>
public sealed class PostgresCommandDeliveryStore(
    ControlPlaneDbContext db,
    ILogger<PostgresCommandDeliveryStore> logger,
    ILifecycleGatewayClient gateway) : ICommandDeliveryStore
{
    public async Task<CommandPullResult> PullAsync(
        CommandPullRequest request,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentOutOfRangeException.ThrowIfLessThan(request.Max, 1);

        try
        {
            return await PullOnceAsync(request, now, cancellationToken);
        }
        catch (DbUpdateException ex) when (AgentEventLog.IsSequenceCollision(ex))
        {
            // A command submission for the same run can read the same next event sequence between
            // this pull's read and its write, because submission does not hold the run row. Nothing
            // committed, so the pull is retried once against the winner's history. ADR-0023.
            db.ChangeTracker.Clear();
            LogSequenceCollision(ex, request.RunId);

            return await PullOnceAsync(request, now, cancellationToken);
        }
    }

    private async Task<CommandPullResult> PullOnceAsync(
        CommandPullRequest request,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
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

        // One sequence read per transaction. The run row is locked above, which excludes the other
        // *run* writers but not a command submission — that one may take the same number and, because
        // its batch inserts the event before updating agent_runs, can even deadlock against this pull.
        // Both shapes are retried by the caller of PullOnceAsync. SPEC §16.11, ADR-0023.
        var eventSequence = candidates.Count == 0
            ? 0
            : await AgentEventLog.NextSequenceAsync(db, request.RunId, cancellationToken);

        if (candidates.Count > 0)
        {
            var existing = await ExistingDeliveriesAsync(request, candidates, cancellationToken);
            var handOverContext = new HandOverContext(
                request,
                existing,
                delivered,
                run,
                now,
                cancellationToken);

            foreach (var candidate in candidates)
            {
                eventSequence = await HandOverAsync(
                    handOverContext,
                    candidate,
                    eventSequence);

                // The cursor advances past a command only once this grant has delivered it, so a
                // command that could not be handed over is offered again next poll instead of being
                // skipped forever. SPEC §16.4.
                if (handOverContext.Existing.TryGetValue(candidate.CommandId, out var row)
                    && row.LeaseEpoch == request.LeaseEpoch
                    && row.Status == CommandDeliveryStatus.Delivered)
                {
                    nextSequence = candidate.Sequence;
                }
            }
        }

        // The deliveries, their events, and the lock they were decided under share one commit, so a
        // worker never receives a command whose Delivered row was not persisted. SPEC §16.4.
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (AgentEventLog.IsSequenceCollision(ex))
        {
            await transaction.RollbackAsync(cancellationToken);
            db.ChangeTracker.Clear();
            throw;
        }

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

        try
        {
            return await AcknowledgeOnceAsync(workerId, runId, commandId, request, status, now, cancellationToken);
        }
        catch (DbUpdateException ex) when (AgentEventLog.IsSequenceCollision(ex))
        {
            // Same collision as a pull: an acknowledgement appends to the run's stream while a command
            // submission may be doing the same. Retried once after the winner committed. ADR-0023.
            db.ChangeTracker.Clear();
            LogSequenceCollision(ex, runId);

            return await AcknowledgeOnceAsync(workerId, runId, commandId, request, status, now, cancellationToken);
        }
    }

    private async Task<CommandAcknowledgementResult> AcknowledgeOnceAsync(
        string workerId,
        string runId,
        string commandId,
        CommandAcknowledgementRequest request,
        CommandDeliveryStatus status,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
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
        var eventSequence = await AgentEventLog.NextSequenceAsync(db, runId, cancellationToken);
        WriteDeliveryEvent(command.CommandId, command.RunId, command.Sequence, request.LeaseId!, delivery, now, ref eventSequence);

        try
        {
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (AgentEventLog.IsSequenceCollision(ex))
        {
            await transaction.RollbackAsync(cancellationToken);
            db.ChangeTracker.Clear();
            throw;
        }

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
    /// The first delivery of a finalization command awaits Gateway credential minting and passes
    /// through the pull's <see cref="CancellationToken"/>. Entity changes and event rows are still
    /// committed together by the single <c>SaveChangesAsync</c> at the end of <see cref="PullAsync"/>.
    /// </remarks>
    private async Task<long> HandOverAsync(
        HandOverContext context,
        CommandRecord candidate,
        long eventSequence)
    {
        var command = candidate.ToDomain();
        context.Existing.TryGetValue(candidate.CommandId, out var record);

        if (record is null)
        {
            record = new CommandDeliveryRecord
            {
                CommandId = candidate.CommandId,
                RunId = candidate.RunId,
                LeaseEpoch = context.Request.LeaseEpoch,
                Status = CommandDeliveryStatus.Accepted,
                Attempt = 0,
            };

            db.CommandDeliveries.Add(record);
            context.Existing[candidate.CommandId] = record;
        }

        var delivery = record.ToDomain();

        // The submitter's window is enforced on every hand-over, not only the first. A command past
        // its ExpiresAt is reported Expired and never delivered again, so a window cannot be outlived
        // by a redelivery loop. SPEC §16.4.
        if (command.IsExpired(context.Now))
        {
            if (delivery.TryAdvance(CommandDeliveryStatus.Expired, context.Now))
            {
                record.Apply(delivery);
                WriteDeliveryEvent(candidate.CommandId, candidate.RunId, candidate.Sequence, context.Request.LeaseId, delivery, context.Now, ref eventSequence);
            }

            return eventSequence;
        }

        // Delivered-to-Delivered is the retry: the same row is handed over again and Attempt counts
        // it, which is the at-least-once behaviour SPEC §16.4 names and never exactly-once. A row in a
        // state no hand-over may leave — Acknowledged, which the worker already has and owes an
        // outcome for — is skipped rather than forced.
        if (!delivery.TryAdvance(CommandDeliveryStatus.Delivered, context.Now))
        {
            return eventSequence;
        }

        MintedCredential? finalizationCredential = null;
        if (command.Type == AgentCommandType.Finalize && delivery.Attempt == 1)
        {
            try
            {
                finalizationCredential = await gateway.MintAsync(
                    context.Run.AttemptId,
                    GrantScope.Finalization,
                    context.CancellationToken);
            }
            catch (Exception ex) when (ex is HttpRequestException
                || ex is TaskCanceledException && !context.CancellationToken.IsCancellationRequested)
            {
                throw new LifecycleGatewayUnavailableException(
                    "The LLM Gateway could not mint the finalization credential for Worker delivery.",
                    ex);
            }

            if (finalizationCredential is null)
            {
                throw new LifecycleGatewayUnavailableException(
                    "The LLM Gateway refused to mint the finalization credential for Worker delivery.");
            }

            // Metadata is safe to persist; the opaque token is carried only by this response and
            // never copied to a run, command, or event row.
            context.Run.CredentialExpiresAt = finalizationCredential.ExpiresAt;
            context.Run.CredentialRequestLimit = finalizationCredential.RequestLimit;
            context.Run.CredentialMaxConcurrentRequests = finalizationCredential.MaxConcurrentRequests;
            context.Run.CredentialInputTokenLimit = finalizationCredential.InputTokenLimit;
            context.Run.CredentialOutputTokenLimit = finalizationCredential.OutputTokenLimit;
        }

        record.Apply(delivery);
        WriteDeliveryEvent(candidate.CommandId, candidate.RunId, candidate.Sequence, context.Request.LeaseId, delivery, context.Now, ref eventSequence);
        context.Delivered.Add(new PulledCommand(command, delivery, finalizationCredential));
        return eventSequence;
    }

    private sealed record HandOverContext(
        CommandPullRequest Request,
        Dictionary<string, CommandDeliveryRecord> Existing,
        List<PulledCommand> Delivered,
        AgentRunRecord Run,
        DateTimeOffset Now,
        CancellationToken CancellationToken);

    /// <summary>
    /// Writes the event for one delivery transition in the same transaction as the row. The caller
    /// supplies the next free per-run sequence and this method advances it. Only the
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
        DateTimeOffset now,
        ref long eventSequence)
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

        AgentEventLog.Append(
            db,
            runId,
            eventSequence++,
            eventType,
            AgentEventSource.Observed,
            now,
            new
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

    private void LogSequenceCollision(DbUpdateException exception, string runId)
    {
        if (logger.IsEnabled(LogLevel.Debug))
        {
            logger.LogDebug(exception, "Retrying a delivery write for run {RunId} after an event sequence collision.", runId);
        }
    }
}
