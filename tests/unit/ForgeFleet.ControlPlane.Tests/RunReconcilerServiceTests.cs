using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.ControlPlane.Reconciliation;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// Drives <see cref="RunReconcilerService"/> against a scripted store. The loop's job is to sweep, keep
/// sweeping on the clock, survive a failing pass, and stop when the host asks — none of which needs a
/// database to observe.
/// </summary>
public sealed class RunReconcilerServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    private static ReconcilerOptions Options(TimeSpan? interval = null, int maxRuns = 100) => new()
    {
        Interval = interval ?? TimeSpan.FromSeconds(30),
        MaxRunsPerPass = maxRuns,
    };

    private static RunReconcilerService CreateService(
        IRunReconcilerStore store,
        TimeProvider clock,
        ReconcilerOptions? options = null,
        ServiceProvider? provider = null)
    {
        // The provider outlives the service it creates: a disposed provider's scope factory throws, and
        // the service would swallow that as a failed pass. A caller may pass its own so the test can
        // dispose it after the service stops.
        provider ??= BuildProvider(store);

        return new RunReconcilerService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            options ?? Options(),
            clock,
            NullLogger<RunReconcilerService>.Instance);
    }

    private static ServiceProvider BuildProvider(IRunReconcilerStore store)
    {
        var services = new ServiceCollection();
        services.AddSingleton(store);
        return services.BuildServiceProvider();
    }

    private static async Task RunUntilAsync(RunReconcilerService service, Func<bool> until)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        await service.StartAsync(deadline.Token);
        try
        {
            while (!until())
            {
                if (deadline.IsCancellationRequested)
                {
                    Assert.Fail("The reconciler did not reach the expected state before the test deadline.");
                }

                await Task.Delay(5, deadline.Token);
            }
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task APass_ReportsWhatItChanged()
    {
        var store = new FakeRunReconcilerStore { Changed = 3 };
        await using var provider = BuildProvider(store);
        var service = CreateService(store, new MutableTimeProvider(Now), provider: provider);

        Assert.Equal(3, await service.RunPassAsync(CancellationToken.None));
        Assert.Equal(1, store.Passes);
    }

    [Fact]
    public async Task AFailingPass_DoesNotEndTheLoop()
    {
        var store = new FakeRunReconcilerStore { ThrowOnFirstPass = new InvalidOperationException("database down") };
        await using var provider = BuildProvider(store);
        var service = CreateService(store, new MutableTimeProvider(Now, autoAdvanceTimers: true), provider: provider);

        await RunUntilAsync(service, () => store.Passes >= 3);

        // The loop kept sweeping after the first pass threw.
        Assert.True(store.Passes >= 3);
    }

    [Fact]
    public async Task TheLoop_SweepsOnItsInterval_AndStopsWhenCancelled()
    {
        var store = new FakeRunReconcilerStore();
        var clock = new MutableTimeProvider(Now, autoAdvanceTimers: true);
        await using var provider = BuildProvider(store);
        var service = CreateService(store, clock, Options(interval: TimeSpan.FromSeconds(10)), provider);

        await RunUntilAsync(service, () => store.Passes >= 2);

        Assert.True(store.Passes >= 2);
    }

    [Fact]
    public async Task EachPass_UsesTheClocksCurrentReading_AndTheConfiguredBound()
    {
        var store = new FakeRunReconcilerStore();
        var clock = new MutableTimeProvider(Now);
        await using var provider = BuildProvider(store);
        var service = CreateService(store, clock, Options(maxRuns: 7), provider);

        clock.Advance(TimeSpan.FromMinutes(5));
        await service.RunPassAsync(CancellationToken.None);

        Assert.Equal(Now.AddMinutes(5), store.LastNow);
        Assert.Equal(7, store.LastMaxRuns);
    }

    /// <summary>
    /// A scripted store. It counts passes, can fail the first one, and records the arguments the service
    /// passed, so the loop's contract is observable without a database.
    /// </summary>
    private sealed class FakeRunReconcilerStore : IRunReconcilerStore
    {
        private int passes;

        public int Changed { get; init; }

        public Exception? ThrowOnFirstPass { get; init; }

        public DateTimeOffset LastNow { get; private set; }

        public int LastMaxRuns { get; private set; }

        public int Passes => Volatile.Read(ref passes);

        public Task<int> ReconcileAsync(DateTimeOffset now, int maxRuns, CancellationToken cancellationToken)
        {
            var pass = Interlocked.Increment(ref passes);
            LastNow = now;
            LastMaxRuns = maxRuns;

            if (ThrowOnFirstPass is { } exception && pass == 1)
            {
                return Task.FromException<int>(exception);
            }

            return Task.FromResult(Changed);
        }
    }
}
