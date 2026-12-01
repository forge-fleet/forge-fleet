using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.Contracts.Tests;

/// <summary>
/// The pure arithmetic behind claim-scoped reservations. The store persists these results under a
/// row lock, so the release-on-expiry rule is proven here without a database. SPEC §15.2, ADR-0015.
/// </summary>
public sealed class RunBudgetStateTests
{
    private static RunBudgetState Budget() => new()
    {
        InputLimit = 10_000,
        OutputLimit = 10_000,
        RequestLimit = 10,
        ReservedFinalizationInput = 1_000,
        ReservedFinalizationOutput = 1_000,
    };

    [Fact]
    public void ReleaseReservation_ReturnsTheHeldAmounts_WithoutRecordingUsage()
    {
        var reserved = Budget().TryReserve(4_000, 1_000).Next;

        var released = reserved.ReleaseReservation(4_000, 1_000, 1);

        Assert.Equal(0, released.OutstandingInputReservations);
        Assert.Equal(0, released.OutstandingOutputReservations);
        Assert.Equal(0, released.OutstandingRequestReservations);
        Assert.Equal(0, released.ActualInputTokens);
        Assert.Equal(0, released.ActualRequests);
        Assert.False(released.HasUnknownUsage);
    }

    [Fact]
    public void AnExpiredReservation_IsUsableAgainAfterRelease()
    {
        var reserved = Budget().TryReserve(9_000, 1_000).Next;

        // While it is held the usable budget is spent, which is the conservative direction.
        Assert.False(reserved.TryReserve(1, 0).IsAllowed);

        // A crash never settles; releasing returns exactly what was held.
        var released = reserved.ReleaseReservation(9_000, 1_000, 1).TryReserve(9_000, 1_000);

        Assert.True(released.IsAllowed);
    }

    [Fact]
    public void Settle_StillHoldsUnknownUsageConservatively()
    {
        // The split into release-then-record must not weaken LLM-03: a null observation is charged
        // at the reserved amount and labelled unknown.
        var settled = Budget()
            .TryReserve(2_500, 2_000)
            .Next
            .Settle(2_500, 2_000, 1, actualInputTokens: null, actualOutputTokens: null);

        Assert.Equal(2_500, settled.ActualInputTokens);
        Assert.Equal(2_000, settled.ActualOutputTokens);
        Assert.Equal(2_500, settled.UnknownInputTokens);
        Assert.Equal(2_000, settled.UnknownOutputTokens);
        Assert.Equal(0, settled.OutstandingInputReservations);
        Assert.Equal(1, settled.ActualRequests);
    }

    [Fact]
    public void Settle_ReturnsTheUnusedRemainder()
    {
        var settled = Budget()
            .TryReserve(4_000, 4_000)
            .Next
            .Settle(4_000, 4_000, 1, actualInputTokens: 1_234, actualOutputTokens: 56);

        Assert.Equal(1_234, settled.ActualInputTokens);
        Assert.Equal(56, settled.ActualOutputTokens);
        Assert.Equal(0, settled.OutstandingInputReservations);
        Assert.Equal(0, settled.OutstandingRequestReservations);
        Assert.False(settled.HasUnknownUsage);
    }
}
