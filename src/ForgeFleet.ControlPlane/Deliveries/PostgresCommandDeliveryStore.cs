using ForgeFleet.Contracts.Events;
using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.Contracts.Llm;
using ForgeFleet.Contracts.Runtime;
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
    /// <summary>
    /// The adapter error codes that make a <c>Failed</c> delivery permanent, so the pull stops offering it. It is
    /// <see cref="RuntimeErrorCodes.PermanentCodes"/> held as a list the query can translate; sharing the value
    /// rather than repeating the rule is what keeps the two from disagreeing. SPEC §16.3, §16.4.
    /// </summary>
    private static readonly List<string> PermanentErrorCodes = [.. RuntimeErrorCodes.PermanentCodes];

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
            // A command submission holds the same run row lock this pull takes, so the two serialize
            // rather than race the sequence. A collision can still arise from a writer that appends
            // to the run's stream without that lock (a lease expiry ending in another transaction);
            // the retry re-reads the winner's history. ADR-0023.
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

        if (lease.RunId != request.RunId)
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

        // One sequence read per transaction. The run row is locked above, and a command submission
        // takes the same lock, so the two serialize instead of competing for the sequence. A writer
        // that does not take the lock (another lease operation ending a different run's lease) can
        // still collide; that is retried by the caller of PullOnceAsync. SPEC §16.11, ADR-0023.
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
        long runId,
        long commandId,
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
        long runId,
        long commandId,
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

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(request.LeaseId);
        var lease = await RowLocks.LockLeaseAsync(db, request.LeaseId, cancellationToken);
        if (lease is null)
        {
            await transaction.CommitAsync(cancellationToken);
            return CommandAcknowledgementResult.Refused(LeaseFence.Lapsed);
        }

        if (lease.RunId != runId)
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
        WriteDeliveryEvent(command.CommandId, command.RunId, command.Sequence, request.LeaseId, delivery, now, ref eventSequence);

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
        long runId,
        long projectId,
        long commandId,
        CancellationToken cancellationToken)
    {
        // The run must be in the caller's project, and the command must be on that run. Both are in the
        // query so another project's command is a plain miss rather than a 403 that confirms it exists.
        // SPEC §12.3, ADR-0030.
        var command = await db.Commands
            .AsNoTracking()
            .Where(c => c.CommandId == commandId && c.RunId == runId)
            .Join(
                db.AgentRuns.AsNoTracking().Where(r => r.ProjectId == projectId),
                c => c.RunId,
                r => r.RunId,
                (c, _) => c)
            .FirstOrDefaultAsync(cancellationToken);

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

        return new CommandInspection(command.ToDomain(), delivery?.ToDomain(), command.Status);
    }

    public async Task<CommandListPage?> ListAsync(
        CommandListQuery query,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentOutOfRangeException.ThrowIfLessThan(query.Max, 1);

        // An unknown run is a 404, not an empty page: a caller must be able to tell "no such run" from
        // "this run has no commands". The project predicate is part of the check, so another project's
        // run is a 404 too rather than a 403 that would confirm it exists. SPEC §12.3, ADR-0030.
        var exists = await db.AgentRuns
            .AsNoTracking()
            .AnyAsync(r => r.RunId == query.RunId && r.ProjectId == query.ProjectId, cancellationToken);

        if (!exists)
        {
            return null;
        }

        // The latest delivery is the row at the command's highest epoch; earlier epochs are history. A
        // command with no row has never been pulled, so its status comes from the command row. The
        // subquery keeps the status filter inside SQL and before the page bound: filtering after paging
        // would drop rows from a page that was already limited and report a short page as complete.
        // ADR-0036.
        var joined = db.Commands
            .AsNoTracking()
            .Where(command => command.RunId == query.RunId && command.Sequence > query.AfterSequence)
            .Select(command => new
            {
                Command = command,
                Delivery = db.CommandDeliveries
                    .Where(delivery => delivery.CommandId == command.CommandId)
                    .OrderByDescending(delivery => delivery.LeaseEpoch)
                    .FirstOrDefault(),
            });

        if (query.Status is { } status)
        {
            // The effective status is the delivery's when one exists, the command row's otherwise. An
            // unknown filter is refused by the endpoint, so this never widens the page silently.
            joined = joined.Where(row =>
                (row.Delivery == null ? row.Command.Status : row.Delivery.Status) == status);
        }

        // One extra row distinguishes "the page was full" from "that was everything".
        var rows = await joined
            .OrderBy(row => row.Command.Sequence)
            .Take(query.Max + 1)
            .ToListAsync(cancellationToken);

        var hasMore = rows.Count > query.Max;
        if (hasMore)
        {
            rows.RemoveAt(rows.Count - 1);
        }

        var summaries = rows.ConvertAll(row => new CommandSummary(
            row.Command.CommandId,
            row.Command.RunId,
            row.Command.Sequence,
            row.Command.Type,
            row.Command.Mode,
            row.Command.ActorId,
            row.Command.CreatedAt,
            row.Command.ExpiresAt,
            row.Delivery?.Status ?? row.Command.Status,
            row.Delivery?.LeaseEpoch));

        // The cursor is the last sequence handed back, so a resumed read neither repeats nor skips the
        // boundary. An empty page leaves the caller's cursor where it was.
        var nextSequence = summaries.Count > 0 ? summaries[^1].Sequence : query.AfterSequence;

        return new CommandListPage(summaries, nextSequence, hasMore);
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
                // `Failed` is retried — a transient transport failure may succeed next time — unless its
                // error code is one the adapter reported as permanent (an unsupported mode or command),
                // in which case re-delivering cannot change the answer and the delivery is done.
                // SPEC §16.3, §16.4.
                && !db.CommandDeliveries.Any(d => d.CommandId == c.CommandId
                    && (d.Status == CommandDeliveryStatus.Applied
                        || d.Status == CommandDeliveryStatus.Rejected
                        || d.Status == CommandDeliveryStatus.Expired
                        || d.Status == CommandDeliveryStatus.Superseded
                        || (d.Status == CommandDeliveryStatus.Failed
                            && d.ErrorCode != null
                            && PermanentErrorCodes.Contains(d.ErrorCode)))))
            // One extra row distinguishes "the batch was full" from "that was everything".
            .OrderBy(c => c.Sequence)
            .Take(request.Max + 1)
            .ToListAsync(cancellationToken);

    private async Task<Dictionary<long, CommandDeliveryRecord>> ExistingDeliveriesAsync(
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

        // Expired and stale-Finalize are terminal decisions that never hand the command over. A Finalize
        // queued while Running is stale once the run has moved past Finalizing — a Kill in particular,
        // which is "immediate access revocation" (SPEC §16.2, §9.1). Handing it over would mint a
        // finalization credential on a run the operator ended. The run row is locked for this pull, so
        // this state is current.
        if (TerminalOutcome(context, command) is { } terminal)
        {
            if (delivery.TryAdvance(terminal.Status, context.Now, terminal.Result, terminal.ErrorCode))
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

        var finalizationCredential = await MintFinalizationCredentialAsync(context, command, delivery);

        record.Apply(delivery);
        WriteDeliveryEvent(candidate.CommandId, candidate.RunId, candidate.Sequence, context.Request.LeaseId, delivery, context.Now, ref eventSequence);
        context.Delivered.Add(new PulledCommand(command, delivery, finalizationCredential));
        return eventSequence;
    }

    private sealed record HandOverContext(
        CommandPullRequest Request,
        Dictionary<long, CommandDeliveryRecord> Existing,
        List<PulledCommand> Delivered,
        AgentRunRecord Run,
        DateTimeOffset Now,
        CancellationToken CancellationToken);

    private readonly record struct TerminalDelivery(
        CommandDeliveryStatus Status,
        string? Result,
        string? ErrorCode);

    /// <summary>
    /// A terminal outcome that must not hand the command over, or <see langword="null"/> when it should
    /// proceed. An expired command is <c>Expired</c>; a <c>Finalize</c> whose run has left
    /// <c>Finalizing</c> (a queued finalize overtaken by <c>Kill</c>) is <c>Superseded</c>, so it can never
    /// mint a credential or run on a killed run. SPEC §16.2, §16.4, §9.1.
    /// </summary>
    private static TerminalDelivery? TerminalOutcome(HandOverContext context, AgentCommand command)
    {
        if (command.IsExpired(context.Now))
        {
            return new TerminalDelivery(CommandDeliveryStatus.Expired, null, null);
        }

        if (command.Type == AgentCommandType.Finalize && context.Run.State != AgentRunState.Finalizing)
        {
            return new TerminalDelivery(
                CommandDeliveryStatus.Superseded,
                "StaleAfterTermination",
                nameof(CommandRejectionReason.NotAcceptableInCurrentState));
        }

        return null;
    }

    /// <summary>
    /// Mints the finalization credential for the first delivery of a <c>Finalize</c> on a run that is
    /// still <c>Finalizing</c>, and records the safe metadata on the run row. The raw token is returned
    /// only in this batch; it is never persisted. SPEC §15.2, ADR-0018.
    /// </summary>
    private async Task<MintedCredential?> MintFinalizationCredentialAsync(
        HandOverContext context,
        AgentCommand command,
        CommandDelivery delivery)
    {
        if (command.Type != AgentCommandType.Finalize || delivery.Attempt != 1)
        {
            return null;
        }

        MintedCredential? credential;
        try
        {
            credential = await gateway.MintAsync(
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

        if (credential is null)
        {
            throw new LifecycleGatewayUnavailableException(
                "The LLM Gateway refused to mint the finalization credential for Worker delivery.");
        }

        context.Run.CredentialExpiresAt = credential.ExpiresAt;
        context.Run.CredentialRequestLimit = credential.RequestLimit;
        context.Run.CredentialMaxConcurrentRequests = credential.MaxConcurrentRequests;
        context.Run.CredentialInputTokenLimit = credential.InputTokenLimit;
        context.Run.CredentialOutputTokenLimit = credential.OutputTokenLimit;
        return credential;
    }

    /// <summary>
    /// Writes the event for one delivery transition in the same transaction as the row. The caller
    /// supplies the next free per-run sequence and this method advances it. Only the
    /// transitions with a name in <see cref="AgentEventNames"/> emit: <c>Delivered</c>,
    /// <c>Applied</c>, and <c>Failed</c>. <c>Acknowledged</c> has no core event name in SPEC §16.11 and
    /// is observed through inspection; <c>Expired</c> is reported as <c>CommandFailed</c> with its
    /// status in the payload, because the vocabulary defines no <c>CommandExpired</c>. ADR-0022.
    /// </summary>
    private void WriteDeliveryEvent(
        long commandId,
        long runId,
        long sequence,
        long leaseId,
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
            // Superseded is reported as a failure: the command was accepted but will never run.
            CommandDeliveryStatus.Superseded => (AgentEventNames.CommandFailed, "Superseded"),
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

    private void LogSequenceCollision(DbUpdateException exception, long runId)
    {
        if (logger.IsEnabled(LogLevel.Debug))
        {
            logger.LogDebug(exception, "Retrying a delivery write for run {RunId} after an event sequence collision.", runId);
        }
    }
}
