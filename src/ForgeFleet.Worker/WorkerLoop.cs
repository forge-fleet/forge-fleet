namespace ForgeFleet.Worker;

/// <summary>
/// The Worker Controller's first real behaviour: hold at most one lease, renew it while holding it,
/// and give it up on shutdown. It deliberately does nothing with the run it holds — no namespace, no
/// Job, no container — because that needs a cluster and its own issue. Acquiring a lease and idling
/// on it is the correct output here. SPEC §11.3, §19 LC-09.
/// </summary>
/// <remarks>
/// One lease at a time is the smallest honest shape: claiming several runs this component cannot
/// execute would only hold them away from a worker that could. Everything the loop decides is
/// driven by the Control Plane's answers — it never infers that it still holds a run from a local
/// timer.
/// </remarks>
public sealed class WorkerLoop(
    ILeaseClient leases,
    WorkerControlPlaneOptions options,
    TimeProvider timeProvider,
    ILogger<WorkerLoop> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation("Worker Controller started as {WorkerId}.", options.WorkerId);
        }

        WorkerLease? held = null;

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                if (held is null)
                {
                    held = await TryClaimAsync(stoppingToken);
                    continue;
                }

                held = await RenewOrLoseAsync(held, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }
        finally
        {
            // The release runs after cancellation, with a token that cannot cancel, so a stopping
            // Worker does not leave a live lease that keeps the run from being claimed. SPEC §11.3.
            if (held is not null)
            {
                await leases.ReleaseAsync(held, CancellationToken.None);
                if (logger.IsEnabled(LogLevel.Information))
                {
                    logger.LogInformation("Released lease {LeaseId} on shutdown.", held.LeaseId);
                }
            }
        }
    }

    /// <summary>
    /// Asks for work once. A Control Plane that cannot be reached means no work is taken: the loop
    /// waits and asks again rather than reusing a stale view of the queue. SPEC §19 LC-09.
    /// </summary>
    /// <returns>The lease to hold, or <see langword="null"/> when nothing could be claimed.</returns>
    private async Task<WorkerLease?> TryClaimAsync(CancellationToken stoppingToken)
    {
        switch (await leases.ClaimAsync(stoppingToken))
        {
            case LeaseAcquisition.Acquired acquired:
                if (logger.IsEnabled(LogLevel.Information))
                {
                    logger.LogInformation(
                        "Claimed run {RunId} at lease epoch {LeaseEpoch}; no Job is created yet.",
                        acquired.Lease.RunId,
                        acquired.Lease.LeaseEpoch);
                }

                return acquired.Lease;

            case LeaseAcquisition.NothingAvailable:
                if (logger.IsEnabled(LogLevel.Debug))
                {
                    logger.LogDebug("No run is available to claim; polling again in {Interval}.", options.PollInterval);
                }

                break;

            case LeaseAcquisition.Unavailable:
                logger.LogWarning("Control Plane unavailable; taking no new work. SPEC §19 LC-09.");
                break;
        }

        await DelayAsync(options.PollInterval, stoppingToken);
        return null;
    }

    /// <summary>
    /// Renews a held lease and returns it, or returns <see langword="null"/> when the worker no longer
    /// holds the run. A fenced or unconfirmed lease is dropped rather than reused: continuing to act
    /// on a lease the Control Plane did not confirm is the partitioned-worker failure the fence exists
    /// to prevent. SPEC §11.3.
    /// </summary>
    private async Task<WorkerLease?> RenewOrLoseAsync(WorkerLease held, CancellationToken stoppingToken)
    {
        await DelayAsync(options.HeartbeatInterval, stoppingToken);
        if (stoppingToken.IsCancellationRequested)
        {
            // Shutdown owns this lease now; renewing it would only delay the release below.
            return held;
        }

        var (outcome, expiresAt) = await leases.HeartbeatAsync(held, stoppingToken);

        switch (outcome)
        {
            case LeaseCallOutcome.Accepted:
                return held with { ExpiresAt = expiresAt ?? held.ExpiresAt };

            case LeaseCallOutcome.Fenced:
                logger.LogWarning(
                    "Lost run {RunId}: lease {LeaseId} was fenced at epoch {LeaseEpoch}.",
                    held.RunId,
                    held.LeaseId,
                    held.LeaseEpoch);

                // The Control Plane already gave the run to somebody else, so there is nothing of
                // ours to release; ending the loop's hold is all that is left to do.
                return null;

            case LeaseCallOutcome.Unavailable:
                // Unreachable Control Plane: stop treating the run as held. The lease will lapse on
                // the Control Plane's side, and the next claim starts from what it reports.
                logger.LogWarning("Control Plane unavailable while renewing lease {LeaseId}; dropping it.", held.LeaseId);
                return null;

            default:
                throw new InvalidOperationException($"Unhandled heartbeat outcome {outcome}.");
        }
    }

    /// <summary>
    /// Waits, and returns quietly when shutdown is requested, so the loop's condition — not an
    /// exception — ends the run.
    /// </summary>
    private async Task DelayAsync(TimeSpan interval, CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(interval, timeProvider, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutdown.
        }
    }
}
