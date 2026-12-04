using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.ControlPlane.Leases;

/// <summary>
/// The grant a claimant receives. The epoch is the fencing token: it must be presented on every
/// later call, and a call without it cannot be judged. SPEC §11.3.
/// </summary>
public sealed record LeaseResponse(
    string LeaseId,
    string RunId,
    string AttemptId,
    string WorkerId,
    long LeaseEpoch,
    DateTimeOffset ExpiresAt,
    DateTimeOffset HeartbeatAt)
{
    public static LeaseResponse FromDomain(Lease lease) => new(
        lease.LeaseId,
        lease.RunId,
        lease.AttemptId,
        lease.WorkerId,
        lease.LeaseEpoch,
        lease.ExpiresAt,
        lease.HeartbeatAt);
}
