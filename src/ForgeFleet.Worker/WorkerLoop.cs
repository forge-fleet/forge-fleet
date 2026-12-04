using ForgeFleet.Contracts.Lifecycle;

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
/// The Worker registers before its first claim, because the Control Plane refuses a lease to a worker
/// it cannot vouch for (ADR-0025). A registration that cannot be confirmed stops the Worker instead of
/// letting it idle as if healthy. On shutdown it marks itself <c>Draining</c>, releases any lease, and
/// deregisters, in that order. SPEC §19, ADR-0025.
/// </para>
/// <para>
/// The cursor is the highest sequence this worker has acknowledged for the run. It is advanced only after
/// the acknowledgement succeeds, so a crash between receiving and acknowledging re-offers the command
/// rather than skipping it — at-least-once, as SPEC §16.4 asks and never exactly-once.
/// </para>
/// </remarks>
public sealed class WorkerLoop(
    ILeaseClient leases,
    ICommandClient commands,
    IWorkerClient workers,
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

        await RegisterAtStartupAsync(stoppingToken);

        // Due at once, so the loop checks the registration before its first claim rather than trusting
        // the startup answer for a whole interval. ADR-0025.
        var nextRegistrationBeat = timeProvider.GetUtcNow();
        WorkerLease? held = null;
        var cursor = 0L;

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                // Liveness of the registration is independent of holding a lease: an idle worker must
                // stay ready to be offered one. A lost or unconfirmed registration is re-registered
                // rather than assumed, and a Control Plane that says Draining ends the loop.
                if (timeProvider.GetUtcNow() >= nextRegistrationBeat)
                {
                    var beat = await BeatRegistrationAsync(stoppingToken);
                    if (beat is RegistrationBeatOutcome.Draining)
                    {
                        break;
                    }

                    if (beat is RegistrationBeatOutcome.Unavailable)
                    {
                        await DelayAsync(options.PollInterval, stoppingToken);
                        continue;
                    }

                    nextRegistrationBeat = timeProvider.GetUtcNow() + options.HeartbeatInterval;
                }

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
            await ShutdownAsync(held);
        }
    }

    /// <summary>
    /// Registers before the first claim and stops the Worker when the Control Plane will not confirm
    /// it. Idling as healthy without a registration is the silent failure SPEC §19 LC-09 forbids: the
    /// worker would look alive while being refused every claim. ADR-0025.
    /// </summary>
    private async Task RegisterAtStartupAsync(CancellationToken stoppingToken)
    {
        var registration = await workers.RegisterAsync(WorkerState.Ready, stoppingToken);

        if (registration.Outcome is WorkerRegistrationOutcome.Refused)
        {
            logger.LogError("Could not register with the Control Plane; refusing to start. SPEC §19 LC-09.");
            throw new InvalidOperationException(
                $"Worker '{options.WorkerId}' could not register with the Control Plane, so it must not start and pretend to take work (SPEC §19 LC-09).");
        }

        // Accepted but not Ready means the platform kept an Unready verdict. Starting a worker that can
        // never be offered work is the same silent failure as starting unregistered, so it stops too.
        if (!registration.CanClaim)
        {
            logger.LogError(
                "Registered but the platform assigns {State}; refusing to start. SPEC §19 LC-09, ADR-0025.",
                registration.State);
            throw new InvalidOperationException(
                $"Worker '{options.WorkerId}' registered but the Control Plane assigns {registration.State}, so it must not start and pretend to take work (SPEC §19 LC-09, ADR-0025).");
        }

        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation("Registered as {WorkerId}.", options.WorkerId);
        }
    }

    /// <summary>
    /// Sends one registration heartbeat and reports whether the Worker should keep running. A heartbeat
    /// the platform does not confirm is re-registered once; if that also fails, the caller waits and
    /// asks again rather than taking work on an unconfirmed identity. A <c>Draining</c> answer ends the
    /// loop, because a draining worker takes no new work (ADR-0025).
    /// </summary>
    private async Task<RegistrationBeatOutcome> BeatRegistrationAsync(CancellationToken stoppingToken)
    {
        var state = await workers.HeartbeatAsync(stoppingToken);

        if (state is null)
        {
            // Re-registration answers with the assigned state, not just success: the platform may have
            // kept an Unready verdict, and the loop must not read acceptance as permission to claim.
            // ADR-0025.
            var reRegistered = await workers.RegisterAsync(WorkerState.Ready, stoppingToken);
            if (!reRegistered.CanClaim)
            {
                logger.LogWarning("Registration heartbeat and re-registration did not confirm readiness; taking no new work.");
                return RegistrationBeatOutcome.Unavailable;
            }

            state = WorkerState.Ready;
        }

        if (state is WorkerState.Draining)
        {
            logger.LogInformation("Control Plane assigned Draining; stopping after releasing any lease.");
            return RegistrationBeatOutcome.Draining;
        }

        if (state is WorkerState.Unready)
        {
            // Unready is the platform's verdict, not something this Worker can clear by asking again:
            // it stops claiming and waits rather than re-registering itself Ready. SPEC §16.3, ADR-0025.
            logger.LogWarning("Control Plane marked this worker Unready; taking no new work.");
            return RegistrationBeatOutcome.Unavailable;
        }

        return RegistrationBeatOutcome.Ready;
    }

    /// <summary>
    /// Marks the Worker draining, gives up any lease, then deregisters — with a token that cannot
    /// cancel, so a stopping Worker does not leave a live lease or a ready registration behind.
    /// SPEC §11.3, §19, ADR-0025.
    /// </summary>
    private async Task ShutdownAsync(WorkerLease? held)
    {
        await workers.RegisterAsync(WorkerState.Draining, CancellationToken.None);

        if (held is not null)
        {
            await leases.ReleaseAsync(held, CancellationToken.None);
            if (logger.IsEnabled(LogLevel.Information))
            {
                logger.LogInformation("Released lease {LeaseId} on shutdown.", held.LeaseId);
            }
        }

        await workers.DeregisterAsync(CancellationToken.None);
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

            case LeaseAcquisition.NotReady notReady:
                // The platform answered a verdict, not an outage. Say which — an operator (or an alert
                // keyed on "unavailable") must not react to a healthy Control Plane as if it were down.
                // The registration heartbeat is the path that can change the verdict. SPEC §19, ADR-0025.
                logger.LogWarning(
                    "Not offered work because this worker is {Readiness}; the Control Plane is up. SPEC §19, ADR-0025.",
                    notReady.Reason);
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
