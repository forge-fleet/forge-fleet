namespace ForgeFleet.Worker;

/// <summary>
/// Placeholder for the Worker Controller: it opens an outbound long-poll or stream to
/// the Control Plane, acquires leases, and creates attempt namespaces from fixed
/// templates. The cloud never dials into the cluster. SPEC §6.2 path 4, §11.3.
/// </summary>
public sealed class WorkerLoop(ILogger<WorkerLoop> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("Worker Controller started; no control-plane connection configured yet.");

        try
        {
            await Task.Delay(Timeout.Infinite, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
    }
}
