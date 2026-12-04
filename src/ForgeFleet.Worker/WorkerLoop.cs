namespace ForgeFleet.Worker;

/// <summary>
/// The Worker Controller's first real behaviour: hold at most one lease, renew it while holding it, pull
/// the commands for the run it leases and acknowledge them, and give the lease up on shutdown. It
/// deliberately does not apply a command to a runtime — no namespace, no Job, no container — because that
/// needs a cluster and its own issue. Receiving and acknowledging is the correct output here.
/// SPEC §11.3, §16.4, §19 LC-09.
/// </summary>
/// <remarks>
/// One lease at a time is the smallest honest shape: claiming several runs this component cannot
/// execute would only hold them away from a worker that could. Everything the loop decides is
/// driven by the Control Plane's answers — it never infers that it still holds a run from a local
/// timer.
/// <para>
/// The cursor is the highest sequence this worker has acknowledged for the run. It is advanced only after
/// the acknowledgement succeeds, so a crash between receiving and acknowledging re-offers the command
/// rather than skipping it — at-least-once, as SPEC §16.4 asks and never exactly-once.
/// </para>
/// </remarks>
public sealed class WorkerLoop(
    ILeaseClient leases,
    ICommandClient commands,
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
        var cursor = 0L;

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                if (held is null)
                {
                    held = await TryClaimAsync(stoppingToken);

                    // A fresh grant is a fresh run for this worker, so the cursor restarts. The Control
                    // Plane decides what is still deliverable; a completed command is never repeated
                    // even when the cursor goes back to zero. SPEC §16.4.
                    cursor = 0;
                    continue;
                }

                held = await RenewOrLoseAsync(held, stoppingToken);
                if (held is null)
                {
                    continue;
                }

                var (nextHeld, nextCursor) = await PollCommandsAsync(held, cursor, stoppingToken);
                held = nextHeld;
                cursor = nextCursor;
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
    /// Pulls the next batch on the held run and carries the cursor forward by what it acknowledged. A
    /// fenced pull ends the hold exactly as a fenced heartbeat does, because both answers mean the run is
    /// not this worker's any more. An unreachable Control Plane leaves the cursor where it was, so the
    /// next successful pull re-offers what was not acknowledged. SPEC §16.4, §11.3.
    /// </summary>
    /// <returns>The lease to keep holding (or <see langword="null"/> when it was lost), and the cursor.</returns>
    private async Task<(WorkerLease? Held, long Cursor)> PollCommandsAsync(
        WorkerLease held,
        long cursor,
        CancellationToken stoppingToken)
    {
        var outcome = await commands.PullAsync(held, cursor, stoppingToken);

        switch (outcome)
        {
            case CommandPullOutcome.Pulled pulled:
                if (pulled.Batch.Commands.Count == 0)
                {
                    if (pulled.Batch.HasMore)
                    {
                        return (held, cursor);
                    }

                    await DelayAsync(options.PollInterval, stoppingToken);
                    return (held, cursor);
                }

                var advanced = await AcknowledgeAsync(held, pulled.Batch, cursor, stoppingToken);
                return (advanced.Held, advanced.Cursor);

            case CommandPullOutcome.Fenced:
                logger.LogWarning(
                    "Lost run {RunId}: the command pull for lease {LeaseId} was fenced.",
                    held.RunId,
                    held.LeaseId);
                return (null, cursor);

            case CommandPullOutcome.Unavailable:
                // Not proof the lease is lost, but not proof it is held either; the loop waits and asks
                // again rather than assuming it caught up. SPEC §19 LC-09.
                await DelayAsync(options.PollInterval, stoppingToken);
                return (held, cursor);

            default:
                throw new InvalidOperationException($"Unhandled pull outcome {outcome}.");
        }
    }

    /// <summary>
    /// Acknowledges each pulled command, then advances the cursor past the last one that succeeded. A
    /// failed acknowledgement stops the batch where it failed: a later command is not acknowledged past a
    /// gap, or a crash would skip the one that failed. A fenced answer ends the hold. SPEC §16.4.
    /// </summary>
    private async Task<(WorkerLease? Held, long Cursor)> AcknowledgeAsync(
        WorkerLease held,
        CommandBatch batch,
        long cursor,
        CancellationToken stoppingToken)
    {
        var advanced = cursor;

        foreach (var command in batch.Commands)
        {
            // Nothing applies a command yet, so the honest report is "received", not "applied". Applied
            // means the adapter confirmed applying the instruction, which no adapter exists to do here.
            // SPEC §12.3, §16.4.
            var outcome = await commands.AcknowledgeAsync(held, command.CommandId, applied: false, stoppingToken);

            switch (outcome)
            {
                case CommandAcknowledgementOutcome.Accepted:
                    advanced = command.Sequence;
                    break;

                case CommandAcknowledgementOutcome.Fenced:
                    logger.LogWarning(
                        "Lost run {RunId} while acknowledging command {CommandId}; dropping the lease.",
                        held.RunId,
                        command.CommandId);
                    return (null, advanced);

                case CommandAcknowledgementOutcome.Refused:
                case CommandAcknowledgementOutcome.Unavailable:
                    // The control plane answered but did not record it, or was unreachable. The cursor
                    // stays behind this command so the next pull re-offers it. SPEC §16.4.
                    await DelayAsync(options.PollInterval, stoppingToken);
                    return (held, advanced);

                default:
                    throw new InvalidOperationException($"Unhandled acknowledgement outcome {outcome}.");
            }
        }

        return (held, advanced);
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
