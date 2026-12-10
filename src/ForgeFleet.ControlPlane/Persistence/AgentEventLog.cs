using System.Text.Json;
using ForgeFleet.Contracts.Events;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace ForgeFleet.ControlPlane.Persistence;

/// <summary>
/// Writes event rows in the caller's transaction. One writer because an event's sequence is per run
/// and assigned at the write, so the ordering is the platform's record rather than an inference from
/// timestamps. Each caller passes its own <see cref="ControlPlaneDbContext"/> and commits it together
/// with the state change the event describes: an event for a change that never committed, or a change
/// with no event, is the bug this shape prevents. SPEC §10, §16.11, ADR-0023.
/// </summary>
internal static class AgentEventLog
{
    /// <summary>The unique index that makes a per-run sequence a database guarantee.</summary>
    public const string SequenceIndex = "IX_agent_events_RunId_Sequence";

    /// <summary>
    /// Whether a failed write lost the race for a per-run sequence rather than failing for another
    /// reason, and so should be retried once.
    /// </summary>
    /// <remarks>
    /// Every command submission now takes the run's row lock before it reads or writes the sequence, so
    /// two submissions serialize and a submission cannot race a claim or pull for the stream. A collision
    /// can still arise from a writer that appends to the run's stream without that lock — a lease
    /// expiry or another lease operation ending in its own transaction — and presents in two shapes,
    /// both ordinary retries:
    /// <list type="bullet">
    /// <item>
    /// <b>Unique violation (<c>23505</c>)</b> on <see cref="SequenceIndex"/> — the lock-less writer read
    /// the same free number and inserted after the winner committed.
    /// </item>
    /// <item>
    /// <b>Deadlock (<c>40P01</c>)</b> — a lock-less writer already holds part of what another writer
    /// needs while that writer holds the run row. PostgreSQL resolves the cycle by aborting one side with
    /// <c>40P01</c>, which is retried; the retry re-reads and recomputes the sequence.
    /// </item>
    /// </list>
    /// A second collision is surfaced rather than looped on, because it would mean something other
    /// than this known interleaving is wrong. SPEC §16.11, ADR-0023.
    /// </remarks>
    public static bool IsSequenceCollision(DbUpdateException exception) =>
        exception.InnerException is PostgresException postgres
        && (postgres.SqlState == PostgresErrorCodes.DeadlockDetected
            || (postgres.SqlState == PostgresErrorCodes.UniqueViolation
                && (postgres.ConstraintName == SequenceIndex
                    || postgres.Detail?.Contains(SequenceIndex, StringComparison.Ordinal) == true)));

    /// <summary>
    /// The next free sequence for a run: one past the highest written, and never below the retention
    /// sweep's high-water mark. Two transactions that compute the same value collide on the unique index,
    /// so the database, not the read, is what serializes them. A command submission holds the run's row
    /// lock, but the read is still not race-free for every writer: a lease operation that appends to the
    /// stream in its own transaction does not take that lock. Every writer therefore treats a collision
    /// as an ordinary retry via <see cref="IsSequenceCollision"/>. The high-water mark matters after a
    /// prune removed every row: without it the next append would restart at 1 and reuse a deleted
    /// number. ADR-0023, ADR-0042.
    /// </summary>
    public static async Task<long> NextSequenceAsync(
        ControlPlaneDbContext db,
        long runId,
        CancellationToken cancellationToken)
    {
        var highest = await db.AgentEvents
            .Where(e => e.RunId == runId)
            .Select(e => (long?)e.Sequence)
            .MaxAsync(cancellationToken);

        var prunedThrough = await db.AgentRuns
            .Where(r => r.RunId == runId)
            .Select(r => r.EventHistoryPrunedThroughSequence)
            .SingleOrDefaultAsync(cancellationToken);

        return Math.Max(highest ?? 0, prunedThrough ?? 0) + 1;
    }

    /// <summary>
    /// Stages one event. The caller owns the transaction and must save and commit it with the change
    /// the event records, so the two are one fact. SPEC §16.11.
    /// </summary>
    /// <param name="payload">
    /// A redacted object serialized to JSON, or <see langword="null"/>. Never pass a token, a secret,
    /// or a raw prompt or response body (SPEC §16.11, LLM-05).
    /// </param>
    public static AgentEventRecord Append(
        ControlPlaneDbContext db,
        long runId,
        long sequence,
        string type,
        AgentEventSource source,
        DateTimeOffset occurredAt,
        object? payload = null)
    {
        var record = new AgentEventRecord
        {
            RunId = runId,
            Sequence = sequence,
            Type = type,
            Source = source,
            OccurredAt = occurredAt,
            PayloadJson = payload is null ? null : JsonSerializer.Serialize(payload),
        };

        db.AgentEvents.Add(record);
        return record;
    }
}
