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

    private static WorkerControlPlaneOptions Options() => new()
    {
        BaseUrl = "http://control-plane.test",
        WorkerId = "worker-a",
        Token = "token",
        PollInterval = TimeSpan.FromSeconds(10),
        HeartbeatInterval = TimeSpan.FromSeconds(15),
    };

    private static WorkerLease Lease() => new("lease-1", "run-1", 3, Now.AddSeconds(60));

    private static WorkerLoop CreateLoop(ILeaseClient client, out AutoAdvancingTimeProvider clock)
    {
        clock = new AutoAdvancingTimeProvider(Now);
        return new WorkerLoop(client, Options(), clock, NullLogger<WorkerLoop>.Instance);
    }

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
}
