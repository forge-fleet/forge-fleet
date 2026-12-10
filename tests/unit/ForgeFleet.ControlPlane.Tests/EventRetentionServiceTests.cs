using ForgeFleet.ControlPlane.Events;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// Drives <see cref="EventRetentionService"/> against a scripted store. The loop's job is to compute the
/// configured cutoff, pass the bounds through, keep sweeping on the clock, and survive a failed pass —
/// none of which needs a database to observe. ADR-0042.
/// </summary>
public sealed class EventRetentionServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 0, 0, 0, TimeSpan.Zero);

    private static EventRetentionOptions Options(TimeSpan? interval = null, int maxEvents = 1000) => new()
    {
        Window = TimeSpan.FromDays(30),
        Interval = interval ?? TimeSpan.FromHours(1),
        MaxEventsPerPass = maxEvents,
        ExemptEventTypes = ["CredentialRevoked"],
    };

    private static EventRetentionService CreateService(
        IEventRetentionStore store,
        TimeProvider clock,
        EventRetentionOptions? options = null,
        ServiceProvider? provider = null)
    {
        provider ??= BuildProvider(store);

        return new EventRetentionService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            options ?? Options(),
            clock,
            NullLogger<EventRetentionService>.Instance);
    }

    private static ServiceProvider BuildProvider(IEventRetentionStore store)
    {
        var services = new ServiceCollection();
        services.AddSingleton(store);
        return services.BuildServiceProvider();
    }

    private static async Task RunUntilAsync(EventRetentionService service, Func<bool> until)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        await service.StartAsync(deadline.Token);
        try
        {
            while (!until())
            {
                if (deadline.IsCancellationRequested)
                {
                    Assert.Fail("The retention sweep did not reach the expected state before the test deadline.");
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
    public async Task EachPass_UsesTheClocksCurrentReading_AndPassesTheConfiguredBounds()
    {
        var store = new FakeEventRetentionStore { Pruned = 4 };
        var clock = new MutableTimeProvider(Now);
        await using var provider = BuildProvider(store);
        var options = Options(maxEvents: 7);
        var service = CreateService(store, clock, options, provider);

        clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(4, await service.RunPassAsync(CancellationToken.None));

        Assert.Equal(Now.AddMinutes(5) - options.Window, store.LastFinishedBefore);
        Assert.Equal(7, store.LastMaxEvents);
        Assert.Equal(options.ExemptEventTypes, store.LastExemptEventTypes);
    }

    [Fact]
    public async Task AFailingPass_DoesNotEndTheLoop()
    {
        var store = new FakeEventRetentionStore { ThrowOnFirstPass = new InvalidOperationException("database down") };
        await using var provider = BuildProvider(store);
        var service = CreateService(
            store,
            new MutableTimeProvider(Now, autoAdvanceTimers: true),
            Options(interval: TimeSpan.FromSeconds(10)),
            provider);

        await RunUntilAsync(service, () => store.Passes >= 3);

        Assert.True(store.Passes >= 3);
    }

    [Fact]
    public async Task TheLoop_SweepsOnItsInterval_AndStopsWhenCancelled()
    {
        var store = new FakeEventRetentionStore();
        var clock = new MutableTimeProvider(Now, autoAdvanceTimers: true);
        await using var provider = BuildProvider(store);
        var service = CreateService(store, clock, Options(interval: TimeSpan.FromSeconds(10)), provider);

        await RunUntilAsync(service, () => store.Passes >= 2);

        Assert.True(store.Passes >= 2);
    }

    private sealed class FakeEventRetentionStore : IEventRetentionStore
    {
        private int passes;

        public int Pruned { get; init; }

        public Exception? ThrowOnFirstPass { get; init; }

        public DateTimeOffset LastFinishedBefore { get; private set; }

        public IReadOnlyCollection<string> LastExemptEventTypes { get; private set; } = [];

        public int LastMaxEvents { get; private set; }

        public int Passes => Volatile.Read(ref passes);

        public Task<int> PruneExpiredAsync(
            DateTimeOffset finishedBefore,
            IReadOnlyCollection<string> exemptEventTypes,
            int maxEvents,
            CancellationToken cancellationToken)
        {
            var pass = Interlocked.Increment(ref passes);
            LastFinishedBefore = finishedBefore;
            LastExemptEventTypes = exemptEventTypes;
            LastMaxEvents = maxEvents;

            if (ThrowOnFirstPass is { } exception && pass == 1)
            {
                return Task.FromException<int>(exception);
            }

            return Task.FromResult(Pruned);
        }
    }
}
