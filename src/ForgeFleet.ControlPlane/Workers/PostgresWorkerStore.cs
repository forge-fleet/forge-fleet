using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.ControlPlane.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;

namespace ForgeFleet.ControlPlane.Workers;

/// <summary>
/// Worker registrations in PostgreSQL. Each write is one transaction, so a second Control Plane
/// instance reads the same row and a restart refreshes it rather than opening a second identity
/// (ADR-0011, ADR-0025).
/// </summary>
/// <remarks>
/// There is no sweeper. A stale registration is not deleted on a timer: it stops being ready by the
/// passage of time, exactly as a lease lapses, and readiness is judged on every read from the row and
/// the configured timeout (ADR-0021, ADR-0025).
/// </remarks>
public sealed class PostgresWorkerStore(
    ControlPlaneDbContext db,
    IOptions<WorkerOptions> options) : IWorkerStore
{
    /// <summary>The primary key a concurrent first registration collides on.</summary>
    private const string PrimaryKeyConstraint = "PK_workers";

    public async Task<(Worker Worker, bool Created)> RegisterAsync(
        string workerId,
        WorkerRegistration registration,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workerId);
        ArgumentNullException.ThrowIfNull(registration);

        try
        {
            return await RegisterOnceAsync(workerId, registration, now, cancellationToken);
        }
        catch (DbUpdateException ex) when (IsDuplicateRegistration(ex))
        {
            // Two instances served the same worker's first registration and both read "no row". The
            // unique key makes one insert lose; the retry sees the winner's row and refreshes it,
            // which is the idempotent answer either caller expected (ADR-0011, ADR-0025).
            db.ChangeTracker.Clear();
            return await RegisterOnceAsync(workerId, registration, now, cancellationToken);
        }
    }

    private async Task<(Worker Worker, bool Created)> RegisterOnceAsync(
        string workerId,
        WorkerRegistration registration,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        // The sticky-Unready and refresh decisions are made from this read, so it takes the row lock:
        // two registrations for one worker must not each read the old state and overwrite the other's
        // write. The missing-row case needs no lock — the primary key decides that race and the retry
        // resolves it. SPEC §7, ADR-0011, ADR-0025.
        var record = await RowLocks.LockWorkerAsync(db, workerId, cancellationToken);

        // A tombstoned worker coming back is a creation from the caller's view: there was no live
        // registration a moment ago. ADR-0025.
        var created = record is null || record.DeregisteredAt is not null;

        if (record is null)
        {
            record = new WorkerRecord
            {
                WorkerId = workerId,
                RegisteredAt = now,
                LastHeartbeatAt = now,
                State = registration.State,
                Capabilities = [.. registration.Capabilities],
                EgressPolicyRevision = registration.EgressPolicyRevision,
            };

            db.Workers.Add(record);
        }
        else
        {
            // A refresh keeps RegisteredAt: a restart must not look like a new worker, and the id is
            // the identity. A tombstoned row (a deregistered worker coming back) revives in place, so
            // its prior verdict is still here to consult. ADR-0025.
            record.DeregisteredAt = null;
            record.LastHeartbeatAt = now;

            // Unready is the platform's verdict and no worker request clears it — not a refresh, not a
            // heartbeat, and not a deregister/register cycle. Only a platform writer clears it, and none
            // exists yet. Deregistration tombstones rather than deletes so this row is still here to
            // say so. SPEC §16.3, ADR-0025.
            if (record.State is not WorkerState.Unready)
            {
                record.State = registration.State;
            }

            record.Capabilities = [.. registration.Capabilities];
            record.EgressPolicyRevision = registration.EgressPolicyRevision;
        }

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return (record.ToDomain(), created);
    }

    public async Task<Worker?> HeartbeatAsync(
        string workerId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workerId);

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        var record = await RowLocks.LockWorkerAsync(db, workerId, cancellationToken);

        if (record is null || record.DeregisteredAt is not null)
        {
            // No live registration is a fact the caller must see as "not registered", not a row invented
            // here. A heartbeat cannot create an identity the worker never asked for. ADR-0025.
            await transaction.CommitAsync(cancellationToken);
            return null;
        }

        // A heartbeat records liveness and nothing else: it must not clear Draining (that would
        // cancel a shutdown) or revive an Unready worker (only the platform assigns that, and only a
        // fresh registration clears it). ADR-0025.
        record.LastHeartbeatAt = now;

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return record.ToDomain();
    }

    public async Task DeregisterAsync(string workerId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workerId);

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        var record = await RowLocks.LockWorkerAsync(db, workerId, cancellationToken);

        if (record is not null && record.DeregisteredAt is null)
        {
            // Tombstone rather than delete: deleting the row would let a following registration insert
            // a fresh one as Ready and lift a platform Unready verdict, which is exactly the gate this
            // change exists to hold. The row is then invisible to readiness and heartbeat, so a claim is
            // still refused as NotRegistered. Deregistering an already-gone worker is not an error.
            // ADR-0025.
            record.DeregisteredAt = now;
            await db.SaveChangesAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    private static bool IsDuplicateRegistration(DbUpdateException exception) =>
        exception.InnerException is PostgresException postgres
        && postgres.SqlState == PostgresErrorCodes.UniqueViolation
        && postgres.ConstraintName == PrimaryKeyConstraint;

    public async Task<WorkerReadiness> ReadinessAsync(
        string workerId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workerId);

        var record = await db.Workers
            .AsNoTracking()
            .SingleOrDefaultAsync(w => w.WorkerId == workerId, cancellationToken);

        return record is null || record.DeregisteredAt is not null
            ? WorkerReadiness.NotRegistered
            : record.ToDomain().ReadinessAt(now, options.Value.HeartbeatTimeout);
    }

    public async Task<IReadOnlyList<WorkerSummary>> ListAsync(
        WorkerReadiness? readiness,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        // A non-positive timeout throws inside ReadinessAt, so the filter is validated here too: a
        // filter that could never match is a caller bug rather than an empty fleet.
        if (readiness is WorkerReadiness.NotRegistered)
        {
            throw new ArgumentOutOfRangeException(
                nameof(readiness),
                readiness,
                "NotRegistered is the absence of a row, so it is not a verdict a listed worker can hold.");
        }

        // A tombstoned row is not a registered worker: readiness says NotRegistered for it, and the
        // tombstone is what carries a platform Unready verdict across a deregister/register cycle
        // (ADR-0025). It is therefore filtered in SQL, where the absence is a fact about the row.
        var rows = await db.Workers
            .AsNoTracking()
            .Where(w => w.DeregisteredAt == null)
            .OrderBy(w => w.WorkerId)
            .ToListAsync(cancellationToken);

        // The verdict is computed per row with the same pure predicate a claim refuses with, so the two
        // cannot disagree. Filtering in memory rather than in a second WHERE keeps the boundary defined
        // once: a SQL copy of "now < LastHeartbeatAt + timeout" could drift from ReadinessAt (ADR-0033).
        var summaries = rows
            .Select(row => row.ToDomain())
            .Select(worker => new WorkerSummary(
                worker.WorkerId,
                worker.RegisteredAt,
                worker.LastHeartbeatAt,
                worker.State,
                worker.ReadinessAt(now, options.Value.HeartbeatTimeout),
                worker.Capabilities,
                worker.EgressPolicyRevision))
            .Where(summary => readiness is null || summary.Readiness == readiness)
            .ToList();

        return summaries;
    }
}
