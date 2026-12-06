using System.Diagnostics.CodeAnalysis;
using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.ControlPlane.Leases;

/// <summary>
/// The outcome of a heartbeat. <see cref="LeaseFence.Accepted"/> carries the lease as renewed;
/// every other value is a refusal the caller answers with <c>409</c>. SPEC §11.3.
/// </summary>
public sealed record LeaseHeartbeatResult(LeaseFence Fence, Lease? Lease)
{
    public static LeaseHeartbeatResult Refused(LeaseFence fence) => new(fence, null);

    public static LeaseHeartbeatResult Renewed(Lease lease) => new(LeaseFence.Accepted, lease);

    /// <summary>
    /// True only for <see cref="LeaseFence.Accepted"/>, where the renewed lease is present, so the caller
    /// reads it after proving the case instead of asserting non-null on the optional member.
    /// </summary>
    public bool TryGetRenewed([NotNullWhen(true)] out Lease? lease)
    {
        lease = Lease;
        return Fence == LeaseFence.Accepted && lease is not null;
    }
}
