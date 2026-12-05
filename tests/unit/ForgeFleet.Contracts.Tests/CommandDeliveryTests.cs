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
    public void DeliveredCommand_MayBeRedelivered_AsARetryThatCountsAnotherAttempt()
    {
        // A worker that lost the response asks again inside the same epoch; at-least-once means the
        // same row is handed over once more and Attempt counts it. SPEC §16.4.
        var delivery = CreateDelivery();
        delivery.TryAdvance(CommandDeliveryStatus.Delivered, Now);

        Assert.True(delivery.TryAdvance(CommandDeliveryStatus.Delivered, Now.AddSeconds(5)));

        Assert.Equal(CommandDeliveryStatus.Delivered, delivery.Status);
        Assert.Equal(2, delivery.Attempt);
        Assert.Equal(Now.AddSeconds(5), delivery.DeliveredAt);
    }

    [Fact]
    public void AnAdaptersConfirmation_MayBeReportedAppliedStraightAfterDelivery_WithoutAnAcknowledgedStep()
    {
        // With an adapter, the Supervisor reports Applied as soon as the adapter confirms; a separate Acknowledged
        // report would be a step the protocol does not need. Acknowledged stays for "received, not yet handed over".
        // SPEC §12.3, §16.3.
        var delivery = CreateDelivery();
        delivery.TryAdvance(CommandDeliveryStatus.Delivered, Now);

        Assert.True(delivery.TryAdvance(CommandDeliveryStatus.Applied, Now));
        Assert.Equal(CommandDeliveryStatus.Applied, delivery.Status);
    }

    [Fact]
    public void DeliveredCommand_MayFail_WhenTheAdapterRefuses()
    {
        // The refusal ends the delivery rather than leaving it to be retried forever (issue #34). SPEC §16.4.
        var delivery = CreateDelivery();
        delivery.TryAdvance(CommandDeliveryStatus.Delivered, Now);

        Assert.True(delivery.TryAdvance(CommandDeliveryStatus.Failed, Now, errorCode: "UnsupportedDeliveryMode"));
        Assert.Equal(CommandDeliveryStatus.Failed, delivery.Status);
    }

    [Fact]
    public void AcknowledgedCommand_IsNotRedelivered()
    {
        // Once the worker has acknowledged, it owes an outcome; handing the command over again would
        // be a duplicate the table does not allow. SPEC §16.4.
        var delivery = CreateDelivery();
        delivery.TryAdvance(CommandDeliveryStatus.Delivered, Now);
        delivery.TryAdvance(CommandDeliveryStatus.Acknowledged, Now);

        Assert.False(delivery.TryAdvance(CommandDeliveryStatus.Delivered, Now));
        Assert.Equal(CommandDeliveryStatus.Acknowledged, delivery.Status);
    }

    [Fact]
    public void Restore_RoundTripsEveryField_SoAStoreMutatesOnlyThroughTryAdvance()
    {
        var snapshot = new CommandDeliverySnapshot
        {
            CommandId = "cmd-9",
            RunId = "run-9",
            LeaseEpoch = 4,
            Status = CommandDeliveryStatus.Acknowledged,
            Attempt = 2,
            DeliveredAt = Now,
            AcknowledgedAt = Now.AddSeconds(1),
            Result = "applied",
            ErrorCode = null,
        };

        var delivery = CommandDelivery.Restore(snapshot);

        Assert.Equal("cmd-9", delivery.CommandId);
        Assert.Equal("run-9", delivery.RunId);
        Assert.Equal(4, delivery.LeaseEpoch);
        Assert.Equal(CommandDeliveryStatus.Acknowledged, delivery.Status);
        Assert.Equal(2, delivery.Attempt);
        Assert.Equal(Now, delivery.DeliveredAt);
        Assert.Equal(Now.AddSeconds(1), delivery.AcknowledgedAt);
        Assert.Equal("applied", delivery.Result);

        // A restored row still obeys the table rather than trusting its snapshot.
        Assert.True(delivery.TryAdvance(CommandDeliveryStatus.Applied, Now.AddSeconds(2)));
        Assert.False(delivery.TryAdvance(CommandDeliveryStatus.Delivered, Now.AddSeconds(3)));
    }

    [Fact]
    public void UndeliveredCommand_CanExpire_WithoutBeingDelivered()
    {
        var delivery = CreateDelivery();

        Assert.True(delivery.TryAdvance(CommandDeliveryStatus.Expired, Now));
        Assert.Equal(0, delivery.Attempt);
    }
}
