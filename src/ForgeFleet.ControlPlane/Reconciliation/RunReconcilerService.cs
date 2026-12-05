namespace ForgeFleet.ControlPlane.Reconciliation;

/// <summary>
/// The deadline reconciler: the background pass the roadmap's "no scheduler" gap was waiting for. It
/// enforces every run's absolute deadline, finishes a run that has stopped, and records its cleanup —
/// the smallest component that makes the lifecycle terminate. SPEC §3, §11.2, §16.5.
/// </summary>
/// <remarks>
/// The loop is deliberately thin. All the rules live in <see cref="ForgeFleet.Contracts.Lifecycle.RunReconciler"/>
/// and all the locking in <see cref="IRunReconcilerStore"/>, so this class only decides when to sweep,
/// logs what a pass did, and keeps sweeping. A slow Gateway or worker cannot stall it because the store
/// never calls one under a lock.
/// <para>
/// Two instances may run this loop against one database: each run is advanced in its own locked
/// transaction and an event collision is retried, so the platform records one transition and one event
/// per run (ADR-0023).
/// </para>
/// </remarks>
public sealed class RunReconcilerService(
    IServiceScopeFactory scopeFactory,
    ReconcilerOptions options,
    TimeProvider timeProvider,
    ILogger<RunReconcilerService> logger) : BackgroundService
{
    /// <summary>
    /// Runs one sweep and reports how many runs it advanced. Public and separate from the loop so a test
    /// drives a single pass without waiting on the interval, and so the loop's failure handling is the
    /// same code the test exercises.
    /// </summary>
    /// <remarks>
    /// A pass that fails must not end the loop: a transient database or Gateway error on one run would
    /// otherwise stop every later deadline from being enforced. The next pass retries the same work
    /// because the query and the decisions are idempotent.
    /// <para>
    /// The store is resolved from a fresh scope per pass because it owns a <c>DbContext</c>, and a hosted
    /// service is a singleton. The scope bounds the unit of work as well as the connection: a pass never
    /// holds one transaction for longer than a run.
    /// </para>
    /// </remarks>
    public async Task<int> RunPassAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<IRunReconcilerStore>();
            var changed = await store.ReconcileAsync(
                timeProvider.GetUtcNow(),
                options.MaxRunsPerPass,
                cancellationToken);

            if (changed > 0 && logger.IsEnabled(LogLevel.Information))
            {
                logger.LogInformation("Deadline reconciler advanced {Count} run(s).", changed);
            }

            return changed;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return 0;
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Deadline reconciler pass failed; retrying at the next interval.");
            return 0;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation(
                "Deadline reconciler started; sweeping every {Interval} at most {MaxRuns} runs per pass.",
                options.Interval,
                options.MaxRunsPerPass);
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
            logger.LogInformation("Deadline reconciler stopped.");
        }
    }
}
