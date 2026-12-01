using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.Contracts.Tests;

public sealed class RunBudgetTests
{
    private static RunBudget CreateBudget() => new()
    {
        InputLimit = 10_000,
        OutputLimit = 10_000,
        RequestLimit = 100,
        ReservedFinalizationInput = 1_000,
        ReservedFinalizationOutput = 1_000,
    };

    [Fact]
    public void OrdinaryRequest_CannotConsumeFinalizationReserve()
    {
        var budget = CreateBudget();

        // 9_000 input is the most an ordinary request can hold once 1_000 is reserved.
        Assert.NotNull(budget.TryReserve(8_999, 1_000));
        Assert.Null(budget.TryReserve(2, 0));
    }

    [Fact]
    public void FinalizationRequest_MayUseTheReserve()
    {
        var budget = CreateBudget();
        var ordinary = budget.TryReserve(9_000, 1_000);
        Assert.NotNull(ordinary);
        ordinary.Settle(9_000, 1_000);

        Assert.Null(budget.TryReserve(500, 0));
        Assert.NotNull(budget.TryReserve(500, 0, allowFinalizationReserve: true));
    }

    [Fact]
    public void OutstandingReservations_CountAsSpent()
    {
        var budget = CreateBudget();

        var first = budget.TryReserve(5_000, 5_000);
        Assert.NotNull(first);

        // Committed usage now includes the open reservation, so this must be rejected.
        Assert.Null(budget.TryReserve(5_000, 5_000));
        Assert.Equal(5_000, budget.OutstandingInputReservations);
        Assert.Equal(5_000, budget.CommittedInputTokens);
    }

    [Fact]
    public void Settle_ReconcilesActualUsage_AndReturnsTheRemainder()
    {
        var budget = CreateBudget();
        var reservation = budget.TryReserve(4_000, 4_000);
        Assert.NotNull(reservation);

        reservation.Settle(actualInput: 1_234, actualOutput: 56);

        Assert.Equal(1_234, budget.ActualInputTokens);
        Assert.Equal(56, budget.ActualOutputTokens);
        Assert.Equal(0, budget.OutstandingInputReservations);
        Assert.Equal(0, budget.OutstandingOutputReservations);
        Assert.False(budget.HasUnknownUsage);
        // The unused part of the reservation is returned: ordinary headroom is the
        // usable limit minus what was actually spent, not minus what was reserved.
        var usableInput = budget.InputLimit - budget.ReservedFinalizationInput;
        Assert.Equal(usableInput - 1_234, usableInput - budget.CommittedInputTokens);
    }

    [Fact]
    public void UnknownUsage_IsHeldConservatively_AndLabeled()
    {
        var budget = CreateBudget();
        var reservation = budget.TryReserve(2_500, 2_000);
        Assert.NotNull(reservation);

        reservation.Settle(actualInput: null, actualOutput: null);

        Assert.True(budget.HasUnknownUsage);
        Assert.Equal(2_500, budget.ActualInputTokens);
        Assert.Equal(2_500, budget.UnknownInputTokens);
        Assert.Equal(2_000, budget.UnknownOutputTokens);
    }

    [Fact]
    public void Release_ReturnsTheWholeReservation()
    {
        var budget = CreateBudget();
        var reservation = budget.TryReserve(3_000, 3_000);
        Assert.NotNull(reservation);

        reservation.Release();

        Assert.Equal(0, budget.ActualInputTokens);
        Assert.Equal(1, budget.ActualRequests);
        Assert.Equal(0, budget.OutstandingInputReservations);
        Assert.False(reservation.IsOpen);
    }

    [Fact]
    public void ClosingAReservationTwice_IsAProgrammingError()
    {
        var budget = CreateBudget();
        var reservation = budget.TryReserve(1, 1);
        Assert.NotNull(reservation);
        reservation.Release();

        Assert.Throws<InvalidOperationException>(reservation.Release);
    }

    [Fact]
    public void Threshold_ReflectsCommittedUsage()
    {
        var budget = new RunBudget
        {
            InputLimit = 1_000,
            OutputLimit = 1_000,
            RequestLimit = 1_000,
            WarningPercent = 85,
            FinalizationPercent = 95,
            HardLimitPercent = 100,
        };

        Assert.Equal(BudgetThreshold.Normal, budget.Threshold);

        var warning = budget.TryReserve(850, 0);
        Assert.NotNull(warning);
        Assert.Equal(BudgetThreshold.Warning, budget.Threshold);

        var finalization = budget.TryReserve(100, 0);
        Assert.NotNull(finalization);
        Assert.Equal(BudgetThreshold.Finalization, budget.Threshold);

        var hard = budget.TryReserve(50, 0);
        Assert.NotNull(hard);
        Assert.Equal(BudgetThreshold.HardLimit, budget.Threshold);
    }

    [Fact]
    public void RequestLimit_AppliesIndependently()
    {
        var budget = new RunBudget { RequestLimit = 2 };

        budget.TryReserve(0, 0)!.Release();
        budget.TryReserve(0, 0)!.Release();

        Assert.Null(budget.TryReserve(0, 0));
    }

    [Fact]
    public void UnlimitedBudget_IsFreshPerRun()
    {
        var first = RunBudget.Unlimited;
        var second = RunBudget.Unlimited;

        Assert.NotSame(first, second);

        var reservation = first.TryReserve(1_000_000, 1_000_000);
        Assert.NotNull(reservation);
        Assert.Equal(BudgetThreshold.Normal, first.Threshold);

        // Spending against one unbounded budget must not affect another.
        Assert.Equal(0, second.CommittedInputTokens);
    }
}
