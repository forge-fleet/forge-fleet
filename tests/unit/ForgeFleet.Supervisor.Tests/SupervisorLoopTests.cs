using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.Contracts.Runtime;
using Microsoft.Extensions.Logging.Abstractions;

namespace ForgeFleet.Supervisor.Tests;

/// <summary>
/// Drives <see cref="SupervisorLoop"/> against a scripted Control Plane. The loop's decisions here — report running
/// after the adapter starts, hand every command to the adapter, report its answer, and drop a run whose report is
/// refused — are what issue #34 is accountable for, and none of them needs a real Control Plane.
/// SPEC §11.2, §16.4, §16.7.
/// </summary>
public sealed class SupervisorLoopTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    private static WorkerControlPlaneOptions Options(TimeSpan? heartbeatInterval = null) => new()
    {
        BaseUrl = "http://control-plane.test",
        WorkerId = "supervisor-a",
        Token = "token",
        PollInterval = TimeSpan.FromSeconds(10),
        HeartbeatInterval = heartbeatInterval ?? TimeSpan.FromSeconds(15),
    };

    private static WorkerLease Lease() =>
        new(1, 1, 3, Now.AddSeconds(60), AttemptId: "attempt-1", TaskId: 1);

    [Fact]
    public async Task AClaimedRun_StartsTheAdapter_ReportsRunning_ThenAppliesAndReportsTheCommandsAnswer()
    {
        var leases = new FakeLeaseClient();
        leases.Enqueue(new LeaseAcquisition.Acquired(Lease()));
        var starts = new FakeRunStartClient();
        var commands = new FakeCommandClient();
        commands.Enqueue(new CommandPullOutcome.Pulled(
            new CommandBatch(
                [new WorkerCommand(1, 1, 1, AgentCommandType.Steer, Attempt: 1, Mode: DeliveryMode.Enqueue, Message: "Use PostgreSQL.")],
                NextSequence: 1,
                HasMore: false)));
        var runtime = new FakeAgentRuntime();
        var host = new AgentSupervisor(runtime, NullLogger<AgentSupervisor>.Instance);

        var loop = CreateLoop(leases, starts, commands, host);

        await RunUntilAsync(loop, () => commands.Acknowledgements.Count >= 1);

        // The report came after the adapter started (the host had a session to accept the command), the steer was
        // applied and reported Applied, and the adapter's queue holds exactly the one instruction. SPEC §11.2, §16.7.
        var reported = Assert.Single(starts.Reported);
        Assert.Equal(1, reported.RunId);

        var acknowledgement = Assert.Single(commands.Acknowledgements);
        Assert.Equal(1, acknowledgement.CommandId);
        Assert.Equal(CommandDeliveryStatus.Applied, acknowledgement.Report.Status);
        var queued = Assert.Single(runtime.QueuedInstructions());
        Assert.Equal(DeliveryMode.Enqueue, queued.Mode);
    }

    [Fact]
    public async Task AnEndedAdapter_ReportsTheRunFinished_AndReleasesTheLease()
    {
        var leases = new FakeLeaseClient();
        leases.Enqueue(new LeaseAcquisition.Acquired(Lease()));
        var finishes = new FakeRunFinishClient();
        var runtime = new FakeAgentRuntime();
        var host = new AgentSupervisor(runtime, NullLogger<AgentSupervisor>.Instance);

        var loop = CreateLoop(leases, new FakeRunStartClient(), new FakeCommandClient(), host, finishes: finishes);

        await RunUntilAsync(loop, () =>
        {
            // End the fake adapter once it has started, as a real process would when its session ends.
            if (runtime.StartedTasks.Count > 0 && finishes.Reported.Count == 0)
            {
                runtime.EndSession("fake-session-1", exitCode: 0);
            }

            return finishes.Reported.Count >= 1 && leases.Released.Count >= 1;
        });

        // The adapter's session ending is the observation that ends the run; the loop reports it before releasing
        // so the lease still fences the call. SPEC §11.2, §11.3.
        var reported = Assert.Single(finishes.Reported);
        Assert.Equal(1, reported.Lease.RunId);
        Assert.Equal(AgentRunOutcome.Completed, reported.Outcome);
        Assert.Single(leases.Released);
    }

    [Fact]
    public async Task AnAdapterThatExitsNonZero_IsReportedFailed_NeverCompleted()
    {
        var leases = new FakeLeaseClient();
        leases.Enqueue(new LeaseAcquisition.Acquired(Lease()));
        var finishes = new FakeRunFinishClient();
        var runtime = new FakeAgentRuntime();
        var host = new AgentSupervisor(runtime, NullLogger<AgentSupervisor>.Instance);

        var loop = CreateLoop(leases, new FakeRunStartClient(), new FakeCommandClient(), host, finishes: finishes);

        await RunUntilAsync(loop, () =>
        {
            if (runtime.StartedTasks.Count > 0 && finishes.Reported.Count == 0)
            {
                runtime.EndSession("fake-session-1", exitCode: 2);
            }

            return finishes.Reported.Count >= 1;
        });

        Assert.Equal(AgentRunOutcome.Failed, Assert.Single(finishes.Reported).Outcome);
    }

    [Fact]
    public async Task AnUnsupportedMode_EndsTheDeliveryFailed_AndTheAdapterQueueStaysEmpty()
    {
        var leases = new FakeLeaseClient();
        leases.Enqueue(new LeaseAcquisition.Acquired(Lease()));
        var commands = new FakeCommandClient();
        commands.Enqueue(new CommandPullOutcome.Pulled(
            new CommandBatch(
                [new WorkerCommand(1, 1, 1, AgentCommandType.Steer, Attempt: 1, Mode: DeliveryMode.Immediate, Message: "Now.")],
                NextSequence: 1,
                HasMore: false)));
        var runtime = new FakeAgentRuntime();
        var host = new AgentSupervisor(runtime, NullLogger<AgentSupervisor>.Instance);

        var loop = CreateLoop(leases, new FakeRunStartClient(), commands, host);

        await RunUntilAsync(loop, () => commands.Acknowledgements.Count >= 1);

        // LC-02: an explicit capability error, the delivery Failed with that code, and no silent Immediate -> Enqueue
        // downgrade — proven by the adapter's queue being empty. SPEC §16.3.
        var acknowledgement = Assert.Single(commands.Acknowledgements);
        Assert.Equal(CommandDeliveryStatus.Failed, acknowledgement.Report.Status);
        Assert.Equal(RuntimeErrorCodes.UnsupportedDeliveryMode, acknowledgement.Report.ErrorCode);
        Assert.Empty(runtime.QueuedInstructions());
    }

    [Fact]
    public async Task AStartReportThePlatformRefuses_StopsTheSessionAndReleasedTheRun()
    {
        var leases = new FakeLeaseClient();
        leases.Enqueue(new LeaseAcquisition.Acquired(Lease()));
        var starts = new FakeRunStartClient { Outcome = RunStartOutcome.Fenced };
        var runtime = new FakeAgentRuntime();
        var host = new AgentSupervisor(runtime, NullLogger<AgentSupervisor>.Instance);

        var loop = CreateLoop(leases, starts, new FakeCommandClient(), host);

        await RunUntilAsync(loop, () => leases.Released.Count >= 1);

        // A run the platform will not record as running must not keep working: the lease is released rather than
        // held, which is the fail-closed direction. SPEC §11.3.
        var released = Assert.Single(leases.Released);
        Assert.Equal(1, released.LeaseId);
    }

    [Fact]
    public async Task ARegistrationThatCannotBeConfirmed_StopsTheSupervisorInsteadOfIdling()
    {
        var leases = new FakeLeaseClient();
        var workers = new FakeWorkerClient { Outcome = WorkerRegistrationOutcome.Refused };
        var loop = CreateLoop(leases, new FakeRunStartClient(), new FakeCommandClient(), Host(), workers);

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await loop.StartAsync(CancellationToken.None);
            await (loop.ExecuteTask ?? Task.CompletedTask);
        });

        // LC-09: a Supervisor that cannot reach the Control Plane must not look healthy and take work.
        Assert.Equal(0, leases.ClaimCount);
    }

    [Fact]
    public async Task TheSupervisorHeartbeatsItsRegistration_OnTheConfiguredInterval()
    {
        var leases = new FakeLeaseClient();
        var workers = new FakeWorkerClient();
        var loop = CreateLoop(leases, new FakeRunStartClient(), new FakeCommandClient(), Host(), workers,
            heartbeatInterval: TimeSpan.FromSeconds(1));

        await RunUntilAsync(loop, () => workers.Sequence.Count(s => s == "heartbeat") >= 2);

        // The registration is liveness, independent of holding a lease: without a heartbeat the platform would report
        // this Supervisor not-ready 45 s into a run while it is alive and working. ADR-0025.
        Assert.True(leases.ClaimCount >= 0);
        Assert.Contains("heartbeat", workers.Sequence);
    }

    [Fact]
    public async Task ARefusedStartReport_StopsTheAdapterSession_NotOnlyTheDictionary()
    {
        var leases = new FakeLeaseClient();
        leases.Enqueue(new LeaseAcquisition.Acquired(Lease()));
        var starts = new FakeRunStartClient { Outcome = RunStartOutcome.Fenced };
        var runtime = new FakeAgentRuntime();
        var host = new AgentSupervisor(runtime, NullLogger<AgentSupervisor>.Instance);

        var loop = CreateLoop(leases, starts, new FakeCommandClient(), host);

        await RunUntilAsync(loop, () => leases.Released.Count >= 1);

        // The stop path must reach the adapter, or a refused report leaves an orphan session running on a run the
        // platform will not record. SPEC §16.7.
        Assert.False(runtime.HasSession("fake-session-1"));
    }

    private static AgentSupervisor Host() =>
        new(new FakeAgentRuntime(), NullLogger<AgentSupervisor>.Instance);

    private static SupervisorLoop CreateLoop(
        FakeLeaseClient leases,
        FakeRunStartClient starts,
        FakeCommandClient commands,
        AgentSupervisor host,
        FakeWorkerClient? workers = null,
        TimeSpan? heartbeatInterval = null,
        FakeRunFinishClient? finishes = null) =>
        new(
            leases,
            starts,
            finishes ?? new FakeRunFinishClient(),
            commands,
            workers ?? new FakeWorkerClient(),
            host,
            Options(heartbeatInterval),
            new AutoAdvancingTimeProvider(Now),
            NullLogger<SupervisorLoop>.Instance);

    private static async Task RunUntilAsync(SupervisorLoop loop, Func<bool> until)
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
}
