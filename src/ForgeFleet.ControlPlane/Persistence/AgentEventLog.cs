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
    /// Two writers of one run's stream can interleave in two shapes, and both are ordinary retries:
    /// <list type="bullet">
    /// <item>
    /// <b>Unique violation (<c>23505</c>)</b> on <see cref="SequenceIndex"/> — the second writer read
    /// the same free number and inserted after the first committed. This is the shape a rejected
    /// command submission produces, because it writes only <c>commands</c> and <c>agent_events</c> and
    /// never updates <c>agent_runs</c>, so it takes neither the row lock nor the version token.
    /// </item>
    /// <item>
    /// <b>Deadlock (<c>40P01</c>)</b> — the two writers already hold one piece each of the other's
    /// need. EF batches a submission as <c>INSERT agent_events</c> → <c>UPDATE agent_runs</c> →
    /// <c>INSERT commands</c>, so a submission can insert the sequence a lock-holding pull or claim is
    /// about to insert and then block on that holder's <c>agent_runs</c> row, while the holder's insert
    /// blocks on the submission's uncommitted tuple. PostgreSQL resolves that cycle by aborting one
    /// side with <c>40P01</c>. A deadlock is exactly the lost-race case, so it is retried; the retry
    /// re-reads and recomputes the sequence, which succeeds now that the other writer has finished.
    /// </item>
    /// </list>
    /// A second collision is surfaced rather than looped on, because it would mean something other
    /// than this known interleaving is wrong. SPEC §16.11, ADR-0023.
    /// </remarks>
    public static bool IsSequenceCollision(DbUpdateException exception) =>
        exception.InnerException is PostgresException postgres
        && (postgres.SqlState == PostgresErrorCodes.DeadlockDetected
            || (postgres.SqlState == PostgresErrorCodes.UniqueViolation
                && (string.Equals(postgres.ConstraintName, SequenceIndex, StringComparison.Ordinal)
                    || postgres.Detail?.Contains(SequenceIndex, StringComparison.Ordinal) == true)));

    /// <summary>
    /// The next free sequence for a run: one past the highest written. Two transactions that compute
    /// the same value collide on the unique index, so the database, not the read, is what serializes
    /// them. Holding the run's row lock does **not** make the read race-free: a rejected command
    /// submission writes only <c>commands</c> and <c>agent_events</c> and never updates <c>agent_runs</c>,
    /// so it takes neither the lock nor the version token. Every writer therefore treats a collision as
    /// an ordinary retry via <see cref="IsSequenceCollision"/>. ADR-0023.
    /// </summary>
    public static async Task<long> NextSequenceAsync(
        ControlPlaneDbContext db,
        string runId,
        CancellationToken cancellationToken)
    {
        var highest = await db.AgentEvents
            .Where(e => e.RunId == runId)
            .Select(e => (long?)e.Sequence)
            .MaxAsync(cancellationToken);

        return (highest ?? 0) + 1;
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
        string runId,
        long sequence,
        string type,
        AgentEventSource source,
        DateTimeOffset occurredAt,
        object? payload = null)
    {
        var record = new AgentEventRecord
        {
            EventId = $"evt-{Guid.NewGuid():n}",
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
