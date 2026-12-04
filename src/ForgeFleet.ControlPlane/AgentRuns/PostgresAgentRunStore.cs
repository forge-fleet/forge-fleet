using System.Text.Json;
using ForgeFleet.Contracts.Events;
using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.ControlPlane.Persistence;
using Microsoft.EntityFrameworkCore;

namespace ForgeFleet.ControlPlane.AgentRuns;

/// <summary>
/// Applies commands to runs held in PostgreSQL and creates new runs. One transaction covers the
/// run row, the command row, and the outbox event, so neither a crash nor a concurrent duplicate
/// can leave them inconsistent. SPEC §10, §12.3, §16.4.
/// </summary>
/// <remarks>
/// Three layers guard a duplicate or a race:
/// <list type="number">
/// <item>The unique index on <c>(RunId, IdempotencyKey)</c> makes two concurrent deliveries collide in the database.</item>
/// <item><c>Version</c> is an EF concurrency token, so a stale update raises rather than overwriting.</item>
/// <item>The applier still decides legality; this class never re-derives a rule.</item>
/// </list>
/// A create is guarded differently: the unique index on <c>AttemptId</c> is what makes "one run per
/// attempt" a database guarantee rather than an endpoint convention. SPEC §16.4.
/// </remarks>
public sealed class PostgresAgentRunStore(
    ControlPlaneDbContext db,
    ILogger<PostgresAgentRunStore> logger) : IAgentRunStore
{
    public async Task<CommandSubmission> SubmitAsync(
        AgentCommand command,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        var runRecord = await db.AgentRuns
            .FirstOrDefaultAsync(r => r.RunId == command.RunId, cancellationToken);

        if (runRecord is null)
        {
            return new CommandSubmission(CommandSubmissionStatus.RunNotFound, null);
        }

        // A replay is answered from the stored row rather than by re-deciding, so a redelivery can
        // never advance the run twice. Matched by idempotency key, which survives a client minting
        // a fresh command id on retry. SPEC §16.4.
        var prior = await db.Commands
            .FirstOrDefaultAsync(
                c => c.RunId == command.RunId && c.IdempotencyKey == command.IdempotencyKey,
                cancellationToken);

        if (prior is not null)
        {
            var replay = AgentCommandApplier.Apply(runRecord.ToDomain(), command, ToDecision(prior), now);
            await transaction.CommitAsync(cancellationToken);
            return new CommandSubmission(
                CommandSubmissionStatus.Submitted,
                new CommandAcceptance(prior.CommandId, prior.RunId, replay, prior.Sequence));
        }

        var run = runRecord.ToDomain();
        var nextSequence = await NextSequenceAsync(command.RunId, cancellationToken);
        var result = AgentCommandApplier.Apply(run, command.WithSequence(nextSequence), null, now);

        if (result is CommandApplyResult.Conflict)
        {
            // A conflict changed nothing, so nothing is persisted and no sequence is consumed.
            // The caller re-reads the run and retries. SPEC §12.3.
            await transaction.CommitAsync(cancellationToken);
            return new CommandSubmission(
                CommandSubmissionStatus.Submitted,
                new CommandAcceptance(command.CommandId, command.RunId, result, nextSequence));
        }

        runRecord.Version = run.Version;
        runRecord.State = run.State;
        runRecord.Outcome = run.Outcome;
        runRecord.StartedAt = run.StartedAt;
        runRecord.FinishedAt = run.FinishedAt;

        var record = CommandRecord.FromDomain(command.WithSequence(nextSequence), result, nextSequence);
        db.Commands.Add(record);

        db.Outbox.Add(new OutboxMessage
        {
            RunId = command.RunId,
            EventType = result is CommandApplyResult.Rejected
                ? AgentEventNames.CommandFailed
                : AgentEventNames.CommandAccepted,
            PayloadJson = JsonSerializer.Serialize(new
            {
                commandId = record.CommandId,
                runId = record.RunId,
                sequence = record.Sequence,
                type = record.Type.ToString(),
                status = record.Status.ToString(),
                state = run.State.ToString(),
                reason = record.ConflictReason?.ToString() ?? record.RejectionReason?.ToString(),
            }),
            OccurredAt = now,
        });

        try
        {
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch (DbUpdateException ex)
        {
            // The unique index on (RunId, IdempotencyKey) is the last line of defense against two
            // concurrent deliveries. Losing that race is a duplicate, not an error.
            await transaction.RollbackAsync(cancellationToken);
            if (logger.IsEnabled(LogLevel.Debug))
            {
                logger.LogDebug(
                    ex,
                    "Concurrent command insert for run {RunId}; treating as duplicate.",
                    command.RunId);
            }

            var winner = await db.Commands
                .AsNoTracking()
                .FirstOrDefaultAsync(
                    c => c.RunId == command.RunId && c.IdempotencyKey == command.IdempotencyKey,
                    cancellationToken);

            if (winner is null)
            {
                throw;
            }

            return new CommandSubmission(
                CommandSubmissionStatus.Submitted,
                new CommandAcceptance(
                    winner.CommandId,
                    winner.RunId,
                    AgentCommandApplier.Apply(runRecord.ToDomain(), command, ToDecision(winner), now),
                    winner.Sequence));
        }

        return new CommandSubmission(
            CommandSubmissionStatus.Submitted,
            new CommandAcceptance(record.CommandId, record.RunId, result, record.Sequence));
    }

    public async Task<CreateRunResult> CreateAsync(
        NewAgentRun run,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(run);

        // A retry is answered from the stored run rather than by inserting again. Matched on the
        // attempt rather than the key: a run is one attempt's execution, so a create that arrives
        // under a fresh key is still a duplicate, not a second run. This read is only the fast path;
        // the unique index on AttemptId is what makes the rule hold against a concurrent create.
        // SPEC §10, §16.4.
        var existing = await db.AgentRuns
            .AsNoTracking()
            .FirstOrDefaultAsync(r => r.AttemptId == run.AttemptId, cancellationToken);

        if (existing is not null)
        {
            return ReplayOrConflict(existing, run, now);
        }

        // A fresh run whose deadline is already past would be born expired. Judged here rather than
        // in the endpoint so the decision sits with the store that knows no run exists yet, and so
        // the endpoint cannot reject a legitimate replay before the lookup. SPEC §3.
        if (run.Deadline <= now)
        {
            return new CreateRunResult.Rejected(CreateRunRejectionReason.DeadlineNotInFuture);
        }

        var agentRun = AgentRun.Create(
            run.RunId,
            run.TaskId,
            run.AgentId,
            run.AttemptId,
            run.Deadline,
            run.CreatedAt);

        var record = AgentRunRecord.FromDomain(agentRun, run.IdempotencyKey);

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        db.AgentRuns.Add(record);

        // The started event is the run's first event and belongs to the same transaction as the row,
        // so a crash cannot leave a run no consumer will ever see announced. SPEC §16.4 step 1.
        db.Outbox.Add(new OutboxMessage
        {
            RunId = agentRun.RunId,
            EventType = AgentEventNames.RunStarted,
            PayloadJson = JsonSerializer.Serialize(new
            {
                runId = agentRun.RunId,
                taskId = agentRun.TaskId,
                agentId = agentRun.AgentId,
                attemptId = agentRun.AttemptId,
                state = agentRun.State.ToString(),
                version = agentRun.Version,
                deadline = agentRun.Deadline,
                actorId = run.ActorId,
            }),
            OccurredAt = run.CreatedAt,
        });

        try
        {
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch (DbUpdateException ex)
        {
            // The unique index on AttemptId, and the primary key, are the last line of defense when
            // two creates pass the read above. Losing that race is a duplicate, not an error.
            await transaction.RollbackAsync(cancellationToken);
            db.ChangeTracker.Clear();

            if (logger.IsEnabled(LogLevel.Debug))
            {
                logger.LogDebug(
                    ex,
                    "Concurrent create for attempt {AttemptId}; treating as a duplicate.",
                    run.AttemptId);
            }

            var winner = await db.AgentRuns
                .AsNoTracking()
                .FirstOrDefaultAsync(r => r.AttemptId == run.AttemptId, cancellationToken);

            if (winner is null)
            {
                throw;
            }

            return ReplayOrConflict(winner, run, now);
        }

        return new CreateRunResult.Created(record);
    }

    public Task<AgentRunRecord?> FindAsync(string runId, CancellationToken cancellationToken) =>
        db.AgentRuns.AsNoTracking().FirstOrDefaultAsync(r => r.RunId == runId, cancellationToken);

    /// <summary>
    /// Answers a create that found an existing run for the attempt. Only the create that made the
    /// run is a replay; a different key asking for different work is a conflict, because returning
    /// the stored run would report success for a create that never happened. A replay of a run that
    /// has already reached its deadline is refused rather than replayed, so a late retry cannot
    /// revive an expired attempt. SPEC §3, §16.3, §16.4.
    /// </summary>
    private static CreateRunResult ReplayOrConflict(
        AgentRunRecord existing,
        NewAgentRun requested,
        DateTimeOffset now)
    {
        var isSameCreate = string.Equals(
                existing.CreateIdempotencyKey,
                requested.IdempotencyKey,
                StringComparison.Ordinal)
            && string.Equals(existing.TaskId, requested.TaskId, StringComparison.Ordinal)
            && string.Equals(existing.AgentId, requested.AgentId, StringComparison.Ordinal);

        if (!isSameCreate)
        {
            return new CreateRunResult.Conflicted(CreateRunConflictReason.AttemptAlreadyHasRun);
        }

        return existing.Deadline <= now
            ? new CreateRunResult.Conflicted(CreateRunConflictReason.ReplayOfExpiredRun)
            : new CreateRunResult.Replayed(existing);
    }

    /// <summary>
    /// The next sequence for this run. Reading the maximum rather than counting rows keeps the
    /// number stable if a row is ever soft-deleted, and the unique index catches two transactions
    /// that compute the same value.
    /// </summary>
    private async Task<long> NextSequenceAsync(string runId, CancellationToken cancellationToken)
    {
        var highest = await db.Commands
            .Where(c => c.RunId == runId)
            .Select(c => (long?)c.Sequence)
            .MaxAsync(cancellationToken);

        return (highest ?? 0) + 1;
    }

    /// <summary>
    /// The decision stored alongside the command. A <c>Rejected</c> record always carries its
    /// reason, so the throw is a corrupt-row guard rather than a reachable branch.
    /// </summary>
    private static CommandDecision ToDecision(CommandRecord record) => record.Rejected switch
    {
        true when record.RejectionReason is { } reason =>
            new CommandDecision(record.ToDomain(), new CommandApplyResult.Rejected(reason)),
        true => throw new InvalidOperationException(
            $"Command '{record.CommandId}' is marked rejected without a reason."),
        false => new CommandDecision(
            record.ToDomain(),
            record.ConflictReason is { } conflict
                ? new CommandApplyResult.Conflict(conflict)
                : new CommandApplyResult.Applied(
                    record.ResultingState
                    ?? throw new InvalidOperationException(
                        $"Command '{record.CommandId}' has no resulting state."))),
    };
}
