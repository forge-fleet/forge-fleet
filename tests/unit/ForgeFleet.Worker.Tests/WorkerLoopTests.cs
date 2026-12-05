using ForgeFleet.Contracts.Lifecycle;
using Microsoft.Extensions.Logging.Abstractions;

namespace ForgeFleet.Worker.Tests;

/// <summary>
/// Drives <see cref="WorkerLoop"/> against a scripted Control Plane. The loop's decisions — take no
/// work when the Control Plane is unreachable, drop a fenced lease, release on shutdown — are what
/// this issue is accountable for, and none of them needs a database to observe.
/// </summary>
public sealed class WorkerLoopTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    private static WorkerControlPlaneOptions Options(TimeSpan? heartbeatInterval = null) => new()
    {
        BaseUrl = "http://control-plane.test",
        WorkerId = "worker-a",
        Token = "token",
        PollInterval = TimeSpan.FromSeconds(10),
        HeartbeatInterval = heartbeatInterval ?? TimeSpan.FromSeconds(15),
    };

    private static WorkerLease Lease() => new("lease-1", "run-1", 3, Now.AddSeconds(60));

    private static WorkerLoop CreateLoop(ILeaseClient client, out AutoAdvancingTimeProvider clock) =>
        CreateLoop(client, new FakeCommandClient(), new FakeWorkerClient(), out clock);

    private static WorkerLoop CreateLoop(
        ILeaseClient client,
        ICommandClient commands,
        IWorkerClient workers,
        out AutoAdvancingTimeProvider clock,
        TimeSpan? heartbeatInterval = null)
    {
        clock = new AutoAdvancingTimeProvider(Now);
        return new WorkerLoop(client, commands, workers, Options(heartbeatInterval), clock, NullLogger<WorkerLoop>.Instance);
    }

    private static WorkerLoop CreateLoop(
        ILeaseClient client,
        ICommandClient commands,
        IWorkerClient workers,
        Contracts.Runtime.IAgentCommandDispatcher dispatcher,
        out AutoAdvancingTimeProvider clock)
    {
        clock = new AutoAdvancingTimeProvider(Now);
        return new WorkerLoop(
            client,
            commands,
            workers,
            Options(),
            clock,
            NullLogger<WorkerLoop>.Instance,
            workspaces: null,
            dispatcher);
    }

    private static WorkerCommand Command(string id, long sequence) =>
        new(id, "run-1", sequence, Contracts.Lifecycle.AgentCommandType.Steer, Attempt: 1);


    /// <summary>
    /// Runs the loop until <paramref name="until"/> holds, then stops it the way the host would.
    /// A timeout fails the test rather than hanging it.
    /// </summary>
    private static async Task RunUntilAsync(WorkerLoop loop, Func<bool> until)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        await loop.StartAsync(deadline.Token);
        try
        {
            while (!until())
            {
                if (deadline.IsCancellationRequested)
                {
                    Assert.Fail("The loop did not reach the expected state before the test deadline.");
                }

                await Task.Delay(5, deadline.Token);
            }
        }
        finally
        {
            await loop.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task TheLoop_TakesNoWork_WhileTheControlPlaneIsUnreachable()
    {
        var client = new FakeLeaseClient();
        client.Enqueue(new LeaseAcquisition.Unavailable(), new LeaseAcquisition.Unavailable());
        var loop = CreateLoop(client, out _);

        await RunUntilAsync(loop, () => client.ClaimCount >= 3);

        // It keeps asking, and it never invents a lease: no heartbeat means nothing was ever held.
        Assert.DoesNotContain("heartbeat", client.Calls);
        Assert.Empty(client.Released);
    }

    [Fact]
    public async Task AClaimedLease_IsRenewed_AndReleasedOnShutdown()
    {
        var client = new FakeLeaseClient();
        client.Enqueue(new LeaseAcquisition.Acquired(Lease()));
        var loop = CreateLoop(client, out _);

        // The lease is held until shutdown, so the release is what stopping the loop must cause.
        await RunUntilAsync(loop, () => client.Calls.Contains("heartbeat"));

        Assert.Contains("heartbeat", client.Calls);
        var released = Assert.Single(client.Released);
        Assert.Equal("lease-1", released.LeaseId);
        Assert.Equal(3, released.LeaseEpoch);
    }

    [Fact]
    public async Task AFencedLease_IsDropped_AndTheLoopAsksForWorkAgain()
    {
        var client = new FakeLeaseClient { HeartbeatOutcome = LeaseCallOutcome.Fenced };
        client.Enqueue(new LeaseAcquisition.Acquired(Lease()));
        var loop = CreateLoop(client, out _);

        await RunUntilAsync(loop, () => client.ClaimCount >= 2);

        // Losing the fence ends the hold, so shutdown has nothing of ours to give back.
        Assert.Empty(client.Released);
        Assert.Single(client.Calls, c => c == "heartbeat");
    }

    [Fact]
    public async Task ALeaseIsNotTreatedAsHeld_WhenARenewalCannotBeConfirmed()
    {
        // An unreachable Control Plane during a heartbeat is not proof the lease is still ours, so
        // the loop drops it exactly as it drops a fenced one. SPEC §19 LC-09.
        var client = new FakeLeaseClient { HeartbeatOutcome = LeaseCallOutcome.Unavailable };
        client.Enqueue(new LeaseAcquisition.Acquired(Lease()));
        var loop = CreateLoop(client, out _);

        await RunUntilAsync(loop, () => client.ClaimCount >= 2);

        Assert.Empty(client.Released);
    }

    [Fact]
    public async Task APulledCommand_IsAcknowledgedAsReceived_NotAsApplied()
    {
        var leases = new FakeLeaseClient();
        leases.Enqueue(new LeaseAcquisition.Acquired(Lease()));
        var commands = new FakeCommandClient();
        commands.Enqueue(new CommandPullOutcome.Pulled(
            new CommandBatch([Command("cmd-1", 1)], NextSequence: 1, HasMore: false)));
        var loop = CreateLoop(leases, commands, new FakeWorkerClient(), out _);

        await RunUntilAsync(loop, () => commands.Acknowledgements.Count >= 1);

        // With no dispatcher configured nothing can apply a command, so the honest status is Acknowledged.
        // Reporting Applied would claim an adapter confirmation that does not exist. SPEC §12.3, §16.4.
        var acknowledged = Assert.Single(commands.Acknowledgements);
        Assert.Equal("cmd-1", acknowledged.CommandId);
        Assert.Equal(CommandDeliveryStatus.Acknowledged, acknowledged.Report.Status);
    }

    [Fact]
    public async Task APulledCommand_IsHandedToTheAdapter_AndReportedApplied_WhenItConfirms()
    {
        var leases = new FakeLeaseClient();
        leases.Enqueue(new LeaseAcquisition.Acquired(Lease()));
        var commands = new FakeCommandClient();
        commands.Enqueue(new CommandPullOutcome.Pulled(
            new CommandBatch([Command("cmd-1", 1)], NextSequence: 1, HasMore: false)));
        var dispatcher = new FakeDispatcher();
        dispatcher.Enqueue(Contracts.Runtime.CommandApplication.Applied());

        var loop = CreateLoop(leases, commands, new FakeWorkerClient(), dispatcher, out _);
        await RunUntilAsync(loop, () => commands.Acknowledgements.Count >= 1);

        // The hand-over happened, and the report is the adapter's confirmation rather than a constant. SPEC §12.3.
        var offered = Assert.Single(dispatcher.Dispatched);
        Assert.Equal("cmd-1", offered.CommandId);
        var report = Assert.Single(commands.Acknowledgements);
        Assert.Equal(Contracts.Lifecycle.CommandDeliveryStatus.Applied, report.Report.Status);
    }

    [Fact]
    public async Task ARefusedCommand_IsReportedFailed_WithTheAdaptersErrorCode()
    {
        var leases = new FakeLeaseClient();
        leases.Enqueue(new LeaseAcquisition.Acquired(Lease()));
        var commands = new FakeCommandClient();
        commands.Enqueue(new CommandPullOutcome.Pulled(
            new CommandBatch([Command("cmd-1", 1)], NextSequence: 1, HasMore: false)));
        var dispatcher = new FakeDispatcher();
        dispatcher.Enqueue(Contracts.Runtime.CommandApplication.Refused("UnsupportedDeliveryMode", "no immediate"));

        var loop = CreateLoop(leases, commands, new FakeWorkerClient(), dispatcher, out _);
        await RunUntilAsync(loop, () => commands.Acknowledgements.Count >= 1);

        // A refusal is Failed with the adapter's code, never Applied and never silently Acknowledged. The Control
        // Plane then stops re-offering a permanent refusal. SPEC §16.3, §16.4.
        var report = Assert.Single(commands.Acknowledgements);
        Assert.Equal(Contracts.Lifecycle.CommandDeliveryStatus.Failed, report.Report.Status);
        Assert.Equal("UnsupportedDeliveryMode", report.Report.ErrorCode);
    }

    [Fact]
    public async Task TheCursorAdvancesOnlyPastWhatWasAcknowledged()
    {
        var leases = new FakeLeaseClient();
        leases.Enqueue(new LeaseAcquisition.Acquired(Lease()));
        var commands = new FakeCommandClient();
        commands.Enqueue(
            new CommandPullOutcome.Pulled(
                new CommandBatch([Command("cmd-1", 1), Command("cmd-2", 2)], NextSequence: 2, HasMore: false)));

        var loop = CreateLoop(leases, commands, new FakeWorkerClient(), out _);
        await RunUntilAsync(loop, () => commands.PullCount >= 2);

        // The first pull starts at zero; the next carries the last acknowledged sequence, so a command
        // that was acknowledged is not offered again. SPEC §16.4.
        Assert.Equal(0, commands.PullCursors[0]);
        Assert.Equal(2, commands.PullCursors[1]);
        Assert.Equal(["cmd-1", "cmd-2"], commands.Acknowledgements.Select(a => a.CommandId));
    }

    [Fact]
    public async Task AFencedPull_DropsTheLease_SoTheLoopDoesNotKeepActingOnIt()
    {
        var leases = new FakeLeaseClient();
        leases.Enqueue(new LeaseAcquisition.Acquired(Lease()));
        var commands = new FakeCommandClient();
        commands.Enqueue(new CommandPullOutcome.Fenced());

        var loop = CreateLoop(leases, commands, new FakeWorkerClient(), out _);
        await RunUntilAsync(loop, () => leases.ClaimCount >= 2);

        // A fenced pull is the Control Plane saying this worker no longer holds the run; shutdown must
        // then have nothing to release. SPEC §11.3.
        Assert.Empty(leases.Released);
        Assert.Empty(commands.Acknowledgements);
    }

    [Fact]
    public async Task AnUnacknowledgedCommand_IsPulledAgain_InsteadOfSkipped()
    {
        var leases = new FakeLeaseClient();
        leases.Enqueue(new LeaseAcquisition.Acquired(Lease()));
        var commands = new FakeCommandClient { AcknowledgementOutcome = CommandAcknowledgementOutcome.Unavailable };
        commands.Enqueue(new CommandPullOutcome.Pulled(
            new CommandBatch([Command("cmd-1", 1)], NextSequence: 1, HasMore: false)));

        var loop = CreateLoop(leases, commands, new FakeWorkerClient(), out _);
        await RunUntilAsync(loop, () => commands.PullCount >= 2);

        // The acknowledgement did not record, so the cursor must stay behind the command: at-least-once
        // means it is re-offered, not lost. SPEC §16.4.
        Assert.Equal(0, commands.PullCursors[1]);
    }

    [Fact]
    public async Task NoCommandsArePulled_WhileNoLeaseIsHeld()
    {
        var leases = new FakeLeaseClient();
        var commands = new FakeCommandClient();
        var loop = CreateLoop(leases, commands, new FakeWorkerClient(), out _);

        await RunUntilAsync(loop, () => leases.ClaimCount >= 2);

        Assert.Equal(0, commands.PullCount);
    }

    [Fact]
    public async Task NoLeaseIsRenewed_WhenNothingWasEverClaimed()
    {
        var client = new FakeLeaseClient();
        var loop = CreateLoop(client, out _);

        await RunUntilAsync(loop, () => client.ClaimCount >= 2);

        Assert.DoesNotContain("heartbeat", client.Calls);
        Assert.DoesNotContain("release", client.Calls);
    }

    [Fact]
    public async Task TheLoopWaits_BetweenPolls_InsteadOfSpinning()
    {
        var client = new FakeLeaseClient();
        var loop = CreateLoop(client, out var clock);

        await RunUntilAsync(loop, () => client.ClaimCount >= 3);

        // Three empty polls must have waited between them; a busy loop would leave this at zero and
        // burn a core while appearing healthy.
        Assert.True(clock.Waits >= 2, $"Expected at least two waits, saw {clock.Waits}.");
    }

    [Fact]
    public async Task TheLoopRegistersBeforeItsFirstClaim()
    {
        var leases = new FakeLeaseClient();
        var workers = new FakeWorkerClient();
        leases.OnCall = workers.Sequence.Add;

        var loop = CreateLoop(leases, new FakeCommandClient(), workers, out _);

        await RunUntilAsync(loop, () => leases.ClaimCount >= 1);

        // A claim the platform would refuse is not a claim at all, so registration must come first, and
        // the first registration is Ready. SPEC §19, ADR-0025.
        var claim = workers.Sequence.IndexOf("claim");
        var register = workers.Sequence.IndexOf("register:Ready");
        Assert.True(register >= 0 && claim > register,
            $"Expected register:Ready before the first claim, saw: {string.Join(", ", workers.Sequence)}");
        Assert.Equal(WorkerState.Ready, workers.Registered[0]);
    }

    [Fact]
    public async Task ARegistrationThatCannotBeConfirmed_StopsTheWorkerInsteadOfIdling()
    {
        var leases = new FakeLeaseClient();
        var workers = new FakeWorkerClient { Outcome = WorkerRegistrationOutcome.Refused };
        var loop = CreateLoop(leases, new FakeCommandClient(), workers, out _);

        // Starting must fail rather than leave a process that looks healthy and claims nothing.
        // The exception surfaces on the loop's own task because a BackgroundService's ExecuteAsync is
        // what the host watches. SPEC §19 LC-09, ADR-0025.
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await loop.StartAsync(CancellationToken.None);
            await (loop.ExecuteTask ?? Task.CompletedTask);
        });

        Assert.Equal(0, leases.ClaimCount);
    }

    [Fact]
    public async Task AWorkerThePlatformKeptUnready_DoesNotStartEvenThoughRegistrationWasAccepted()
    {
        var leases = new FakeLeaseClient();
        var workers = new FakeWorkerClient { Unready = true };
        var loop = CreateLoop(leases, new FakeCommandClient(), workers, out _);

        // Acceptance is not permission: the platform kept its Unready verdict, so there is no work this
        // worker can be offered. Starting would be the silent failure LC-09 names. ADR-0025.
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await loop.StartAsync(CancellationToken.None);
            await (loop.ExecuteTask ?? Task.CompletedTask);
        });

        Assert.Equal(0, leases.ClaimCount);
    }

    [Fact]
    public async Task OnShutdown_TheLoopDrainsReleasesItsLease_ThenDeregisters()
    {
        var leases = new FakeLeaseClient();
        leases.Enqueue(new LeaseAcquisition.Acquired(Lease()));
        var workers = new FakeWorkerClient();
        leases.OnCall = workers.Sequence.Add;

        var loop = CreateLoop(leases, new FakeCommandClient(), workers, out _);
        await RunUntilAsync(loop, () => leases.Calls.Contains("heartbeat"));

        // Drain first so the platform stops offering work, then give the lease back, then leave the
        // registry. Any other order either keeps the run blocked or offers work to a departing worker.
        // SPEC §11.3, §19, ADR-0025.
        var drain = workers.Sequence.LastIndexOf("register:Draining");
        var release = workers.Sequence.LastIndexOf("release");
        var deregister = workers.Sequence.LastIndexOf("deregister");

        Assert.True(drain >= 0 && release > drain && deregister > release,
            $"Expected register:Draining then release then deregister, saw: {string.Join(", ", workers.Sequence)}");
        Assert.Equal(1, workers.DeregisterCount);
    }

    [Fact]
    public async Task WhenThePlatformMarksTheWorkerUnready_TheLoopTakesNoWork()
    {
        var leases = new FakeLeaseClient();
        var workers = new FakeWorkerClient();
        // The platform keeps answering Unready, as a real one would until an operator intervenes.
        workers.HeartbeatDefault = WorkerState.Unready;
        var loop = CreateLoop(leases, new FakeCommandClient(), workers, out _, heartbeatInterval: TimeSpan.FromSeconds(1));

        await RunUntilAsync(loop, () => workers.Sequence.Count(s => s == "heartbeat") >= 2);

        // Unready is the platform's verdict and must not be cleared by re-registering; the loop simply
        // stops claiming. SPEC §16.3, ADR-0025.
        Assert.Equal(0, leases.ClaimCount);
        Assert.DoesNotContain("register:Ready", workers.Sequence.Skip(1));
    }

    [Fact]
    public async Task WhenThePlatformAssignsDraining_TheLoopStopsClaiming()
    {
        var leases = new FakeLeaseClient();
        var workers = new FakeWorkerClient();
        workers.Heartbeats.Enqueue(WorkerState.Draining);

        // A short registration interval so the drain is observed before the first claim; otherwise the
        // test would spend two poll cycles claiming before the platform had a chance to say no.
        var loop = CreateLoop(leases, new FakeCommandClient(), workers, out _, heartbeatInterval: TimeSpan.FromSeconds(1));

        await RunUntilAsync(loop, () => workers.Sequence.Contains("deregister"));

        // A draining worker must not be given work, and must not keep asking for it once the platform
        // has said so. SPEC §19, ADR-0025.
        Assert.Equal(0, leases.ClaimCount);
        Assert.Equal(1, workers.DeregisterCount);
    }
}
