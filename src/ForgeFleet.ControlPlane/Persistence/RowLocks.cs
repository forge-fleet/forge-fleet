using Microsoft.EntityFrameworkCore;

namespace ForgeFleet.ControlPlane.Persistence;

/// <summary>
/// The two row locks every lease-scoped write takes, in the one order that keeps two instances from
/// deadlocking: the run first, then its lease. A pull, an acknowledgement, a heartbeat, and a release
/// all obey this order, so a worker's command traffic and its lease traffic cannot lock in opposite
/// directions. SPEC §11.3, ADR-0021.
/// </summary>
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
}
