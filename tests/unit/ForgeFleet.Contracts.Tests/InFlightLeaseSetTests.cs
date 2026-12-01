using ForgeFleet.Contracts.Llm;

namespace ForgeFleet.Contracts.Tests;

public sealed class InFlightLeaseSetTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    private static InFlightLease Live(string id) => new(id, Now.AddMinutes(5));

    private static InFlightLease Expired(string id) => new(id, Now.AddSeconds(-1));

    [Fact]
    public void AnEmptySet_HasNoLiveClaims()
    {
        Assert.Equal(0, InFlightLeaseSet.Empty.LiveCountAt(Now));
    }

    [Fact]
    public void AnExpiredLease_DoesNotCountAgainstTheCap()
    {
        // This is the leak fix in one assertion: the claim exists in the row but holds no slot once
        // its lease has passed, so a crashed owner stops blocking the attempt. SPEC §15.2.
        var leases = new InFlightLeaseSet([Live("a"), Expired("b")]);

        Assert.Equal(1, leases.LiveCountAt(Now));
    }

    [Fact]
    public void ALeaseIsLive_UntilItsExpiryInstant()
    {
        var lease = new InFlightLease("a", Now);

        // At the boundary it has lapsed; a heartbeat must renew strictly before this instant.
        Assert.False(lease.IsLiveAt(Now));
        Assert.True(lease.IsLiveAt(Now.AddTicks(-1)));
    }

    [Fact]
    public void LiveAt_FiltersByTheCallersClock()
    {
        var leases = new InFlightLeaseSet([Live("a"), Expired("b")]);

        var live = leases.LiveAt(Now);

        var only = Assert.Single(live);
        Assert.Equal("a", only.ClaimId);
    }
}
