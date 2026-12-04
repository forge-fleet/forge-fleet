using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.Contracts.Tests;

/// <summary>
/// The fencing predicate is the one rule the Worker and the Control Plane must not disagree about,
/// so it is tested here rather than only through the store that uses it. SPEC §11.3.
/// </summary>
public sealed class LeaseFenceTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    private static Lease CreateLease(long epoch = 3, DateTimeOffset? expiresAt = null) => new()
    {
        LeaseId = "lease-1",
        RunId = "run-1",
        AttemptId = "attempt-1",
        WorkerId = "worker-a",
        LeaseEpoch = epoch,
        ExpiresAt = expiresAt ?? Now.AddSeconds(60),
        HeartbeatAt = Now,
    };

    [Fact]
    public void TheOwnerAtTheCurrentEpoch_MayWrite()
    {
        var lease = CreateLease();

        Assert.Equal(LeaseFence.Accepted, lease.CheckWrite(3, "worker-a", 3, Now));
    }

    [Fact]
    public void ADifferentWorker_IsRefused_EvenWithTheRightEpoch()
    {
        // Knowing the epoch must not be enough: otherwise any worker that read the run could act.
        var lease = CreateLease();

        Assert.Equal(LeaseFence.WrongWorker, lease.CheckWrite(3, "worker-b", 3, Now));
    }

    [Fact]
    public void AStaleEpoch_IsRefused_SoALateResultFromAnOlderEpochCannotLand()
    {
        var lease = CreateLease(epoch: 3);

        // The run has moved to epoch 4, so the old holder's write is a late result. SPEC §11.3.
        Assert.Equal(LeaseFence.StaleEpoch, lease.CheckWrite(4, "worker-a", 3, Now));
    }

    [Fact]
    public void PresentingAnEpochTheRunDoesNotHave_IsRefused()
    {
        // The presented epoch is itself part of the fence: echoing a future epoch must not pass.
        var lease = CreateLease(epoch: 3);

        Assert.Equal(LeaseFence.StaleEpoch, lease.CheckWrite(3, "worker-a", 4, Now));
    }

    [Fact]
    public void TheOwnerCannotWriteThroughAReleasedLease()
    {
        var lease = CreateLease() with { EndedAt = Now.AddSeconds(-1) };

        Assert.Equal(LeaseFence.Lapsed, lease.CheckWrite(3, "worker-a", 3, Now));
    }

    [Fact]
    public void TheLeaseLapsesAtItsExpiryInstant()
    {
        var lease = CreateLease(expiresAt: Now);

        Assert.Equal(LeaseFence.Lapsed, lease.CheckWrite(3, "worker-a", 3, Now));
        Assert.Equal(LeaseFence.Accepted, lease.CheckWrite(3, "worker-a", 3, Now.AddTicks(-1)));
    }

    [Fact]
    public void Renewing_MovesTheExpiryForward_AndKeepsTheEpoch()
    {
        var lease = CreateLease();

        var renewed = lease.Renew(Now.AddSeconds(30), TimeSpan.FromSeconds(60));

        Assert.Equal(Now.AddSeconds(90), renewed.ExpiresAt);
        Assert.Equal(Now.AddSeconds(30), renewed.HeartbeatAt);
        Assert.Equal(lease.LeaseEpoch, renewed.LeaseEpoch);
        Assert.Equal(lease.LeaseId, renewed.LeaseId);
    }

    [Fact]
    public void RenewingForNoTime_Throws_RatherThanGrantingALapsedLease()
    {
        var lease = CreateLease();

        Assert.Throws<ArgumentOutOfRangeException>(() => lease.Renew(Now, TimeSpan.Zero));
    }
}
