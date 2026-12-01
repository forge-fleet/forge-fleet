using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.Contracts.Tests;

public sealed class CommandDeliveryTests
{
    private static CommandDelivery CreateDelivery() => new()
    {
        CommandId = "cmd-1",
        RunId = "run-1",
        LeaseEpoch = 3,
    };

    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch;

    [Fact]
    public void NewDelivery_IsAccepted_MeaningPersistedOnly()
    {
        var delivery = CreateDelivery();

        Assert.Equal(CommandDeliveryStatus.Accepted, delivery.Status);
        Assert.Equal(0, delivery.Attempt);
        Assert.Null(delivery.DeliveredAt);
    }

    [Fact]
    public void HappyPath_AdvancesThroughToApplied()
    {
        var delivery = CreateDelivery();

        Assert.True(delivery.TryAdvance(CommandDeliveryStatus.Delivered, Now));
        Assert.True(delivery.TryAdvance(CommandDeliveryStatus.Acknowledged, Now));
        Assert.True(delivery.TryAdvance(CommandDeliveryStatus.Applied, Now));

        Assert.Equal(CommandDeliveryStatus.Applied, delivery.Status);
        Assert.Equal(1, delivery.Attempt);
        Assert.Equal(Now, delivery.DeliveredAt);
        Assert.Equal(Now, delivery.AcknowledgedAt);
    }

    [Fact]
    public void Applied_IsTerminal_SoAReplayCannotRegressIt()
    {
        var delivery = CreateDelivery();
        delivery.TryAdvance(CommandDeliveryStatus.Delivered, Now);
        delivery.TryAdvance(CommandDeliveryStatus.Acknowledged, Now);
        delivery.TryAdvance(CommandDeliveryStatus.Applied, Now);

        Assert.False(delivery.TryAdvance(CommandDeliveryStatus.Delivered, Now));
        Assert.Equal(CommandDeliveryStatus.Applied, delivery.Status);
    }

    [Fact]
    public void FailedDelivery_MayBeRetried_AndCountsAttempts()
    {
        var delivery = CreateDelivery();
        delivery.TryAdvance(CommandDeliveryStatus.Delivered, Now);
        delivery.TryAdvance(CommandDeliveryStatus.Failed, Now, errorCode: "WorkerOffline");

        Assert.True(delivery.TryAdvance(CommandDeliveryStatus.Delivered, Now.AddMinutes(1)));
        // The error code from the previous attempt is retained for diagnosis.
        Assert.Equal("WorkerOffline", delivery.ErrorCode);
        Assert.Equal(2, delivery.Attempt);
    }

    [Fact]
    public void UndeliveredCommand_CanExpire_WithoutBeingDelivered()
    {
        var delivery = CreateDelivery();

        Assert.True(delivery.TryAdvance(CommandDeliveryStatus.Expired, Now));
        Assert.Equal(0, delivery.Attempt);
    }
}
