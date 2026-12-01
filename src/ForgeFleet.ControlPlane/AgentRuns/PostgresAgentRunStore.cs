using System.Text.Json;
using ForgeFleet.Contracts.Events;
using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.ControlPlane.Persistence;
using Microsoft.EntityFrameworkCore;

namespace ForgeFleet.ControlPlane.AgentRuns;

/// <summary>
/// Applies commands to runs held in PostgreSQL. One transaction covers the run update, the command
/// row, and the outbox event, so neither a crash nor a concurrent duplicate can leave them
/// inconsistent. SPEC §10, §12.3, §16.4.
/// </summary>
/// <remarks>
/// Three layers guard a duplicate or a race:
/// <list type="number">
/// <item>The unique index on <c>(RunId, IdempotencyKey)</c> makes two concurrent deliveries collide in the database.</item>
/// <item><c>Version</c> is an EF concurrency token, so a stale update raises rather than overwriting.</item>
/// <item>The applier still decides legality; this class never re-derives a rule.</item>
/// </list>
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
