using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.ControlPlane.Leases;

/// <summary>The outcome of a release. Refusals are explicit so a stale worker learns it lost the run.</summary>
public sealed record LeaseReleaseResult(LeaseReleaseOutcome Outcome, Lease? Lease)
{
    public bool IsOwnedByCaller =>
        Outcome is LeaseReleaseOutcome.Released or LeaseReleaseOutcome.AlreadyEnded;
}
