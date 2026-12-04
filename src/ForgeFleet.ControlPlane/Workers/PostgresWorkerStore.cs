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
        var record = await db.Workers
            .FromSql($"""SELECT * FROM control_plane.workers WHERE "WorkerId" = {workerId} FOR UPDATE""")
            .SingleOrDefaultAsync(cancellationToken);
        var created = record is null;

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
            // the identity. The declared state is the worker's to set on registration, which is how a
            // worker that was Draining comes back Ready. ADR-0025.
            record.LastHeartbeatAt = now;

            // Unready is the platform's verdict and a worker's own registration may not clear it, or a
            // worker (or one transient blip that makes the loop re-register) would erase the very gate
            // it was refused by. Only a platform writer clears it, and none exists yet. ADR-0025.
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

        var record = await db.Workers
            .FromSql($"""SELECT * FROM control_plane.workers WHERE "WorkerId" = {workerId} FOR UPDATE""")
            .SingleOrDefaultAsync(cancellationToken);

        if (record is null)
        {
            // No registration is a fact the caller must see as "not registered", not a row invented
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

    public async Task DeregisterAsync(string workerId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workerId);

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        var record = await db.Workers
            .FromSql($"""SELECT * FROM control_plane.workers WHERE "WorkerId" = {workerId} FOR UPDATE""")
            .SingleOrDefaultAsync(cancellationToken);

        if (record is not null)
        {
            // Deleting the row is the honest statement: the worker no longer exists as far as the
            // platform is concerned, so a later claim is refused as NotRegistered. Deregistering a
            // worker that is already gone is not an error. ADR-0025.
            db.Workers.Remove(record);
            await db.SaveChangesAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    private static bool IsDuplicateRegistration(DbUpdateException exception) =>
        exception.InnerException is PostgresException postgres
        && postgres.SqlState == PostgresErrorCodes.UniqueViolation
        && string.Equals(postgres.ConstraintName, PrimaryKeyConstraint, StringComparison.Ordinal);

    public async Task<WorkerReadiness> ReadinessAsync(
        string workerId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workerId);

        var record = await db.Workers
            .AsNoTracking()
            .SingleOrDefaultAsync(w => w.WorkerId == workerId, cancellationToken);

        return record is null
            ? WorkerReadiness.NotRegistered
            : record.ToDomain().ReadinessAt(now, options.Value.HeartbeatTimeout);
    }
}
