namespace ForgeFleet.ControlPlane.Events;

/// <summary>
/// The background sweep that bounds <c>agent_events</c>. All the policy is in
/// <see cref="EventRetentionOptions"/> and all the locking in <see cref="IEventRetentionStore"/>, so this
/// class only decides when to sweep, computes the window's cutoff from the clock, and keeps sweeping.
/// SPEC §19, ADR-0042.
/// </summary>
/// <remarks>
/// A failing pass must not end the loop: a transient database error would otherwise stop every later
/// sweep. The next pass retries the same work because the delete and the high-water mark are
/// idempotent, and two instances may sweep at once for the same reason. ADR-0042.
/// </remarks>
public sealed class EventRetentionService(
    IServiceScopeFactory scopeFactory,
    EventRetentionOptions options,
    TimeProvider timeProvider,
    ILogger<EventRetentionService> logger) : BackgroundService
{
    /// <summary>
    /// Runs one sweep and returns the number of runs whose pruned high-water mark advanced. Public and
    /// separate from the loop so a test drives a single pass without waiting on the interval.
    /// </summary>
    public async Task<int> RunPassAsync(CancellationToken cancellationToken)
    {
        try
        {
            var finishedBefore = timeProvider.GetUtcNow() - options.Window;

            await using var scope = scopeFactory.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<IEventRetentionStore>();
            var pruned = await store.PruneExpiredAsync(
                finishedBefore,
                options.ExemptEventTypes,
                options.MaxEventsPerPass,
                cancellationToken);

            if (pruned > 0 && logger.IsEnabled(LogLevel.Information))
            {
                logger.LogInformation(
                    "Event retention pruned history for {Count} run(s) finished before {FinishedBefore}.",
                    pruned,
                    finishedBefore);
            }

            return pruned;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return 0;
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Event retention pass failed; retrying at the next interval.");
            return 0;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation(
                "Event retention started; sweeping every {Interval}, keeping {Window}, at most {MaxEvents} events per pass.",
                options.Interval,
                options.Window,
                options.MaxEventsPerPass);
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            await RunPassAsync(stoppingToken);

            try
            {
                await Task.Delay(options.Interval, timeProvider, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }

        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation("Event retention stopped.");
        }
    }
}
