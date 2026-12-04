using Microsoft.EntityFrameworkCore;

namespace ForgeFleet.ControlPlane.Persistence;

/// <summary>
/// The row locks a Control Plane write takes before it decides from a row. One home for the
/// <c>SELECT … FOR UPDATE</c> that EF Core cannot express, so every writer locks the same way.
/// </summary>
/// <remarks>
/// The lease-scoped locks have one required order — the run first, then its lease — so a pull, an
/// acknowledgement, a heartbeat, and a release cannot lock in opposite directions and deadlock.
/// SPEC §11.3, ADR-0021.
/// </remarks>
internal static class RowLocks
{
    public static async Task<AgentRunRecord?> LockRunAsync(
        ControlPlaneDbContext db,
        string runId,
        CancellationToken cancellationToken)
    {
        var rows = await db.AgentRuns
            .FromSql($"""SELECT * FROM control_plane.agent_runs WHERE "RunId" = {runId} FOR UPDATE""")
            .ToListAsync(cancellationToken);

        return rows.Count == 0 ? null : rows[0];
    }

    public static async Task<LeaseRecord?> LockLeaseAsync(
        ControlPlaneDbContext db,
        string leaseId,
        CancellationToken cancellationToken)
    {
        var rows = await db.Leases
            .FromSql($"""SELECT * FROM control_plane.leases WHERE "LeaseId" = {leaseId} FOR UPDATE""")
            .ToListAsync(cancellationToken);

        return rows.Count == 0 ? null : rows[0];
    }

    /// <summary>
    /// The worker's row, locked for a read-modify-write. Registration decides its write from this read
    /// — including whether a platform <c>Unready</c> verdict stands — so a concurrent writer must not
    /// be able to replace the state between the read and the commit. ADR-0025.
    /// </summary>
    public static async Task<WorkerRecord?> LockWorkerAsync(
        ControlPlaneDbContext db,
        string workerId,
        CancellationToken cancellationToken)
    {
        var rows = await db.Workers
            .FromSql($"""SELECT * FROM control_plane.workers WHERE "WorkerId" = {workerId} FOR UPDATE""")
            .ToListAsync(cancellationToken);

        return rows.Count == 0 ? null : rows[0];
    }
}
