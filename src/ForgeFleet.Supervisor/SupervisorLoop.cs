using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.Contracts.Runtime;
using ForgeFleet.ControlPlaneClients;

namespace ForgeFleet.Supervisor;

/// <summary>
/// The Supervisor's own lease loop: claim a run, start the adapter, report it running so the Control Plane moves
/// <c>Starting → Running</c>, then pull the run's commands, apply each to the adapter, and report what the adapter
/// said. It fails closed when the Control Plane cannot be reached, exactly as the Worker does, because a Supervisor
/// that cannot report is one whose run nobody can end. SPEC §11.2, §11.3, §16.4, §19 LC-09.
/// </summary>
/// <remarks>
/// This is the small process inside the agent image, not a coding engine: it holds the lease and owns the
/// report-observed-from-claim separation, while the semantic work belongs to <see cref="IAgentRunHost"/>'s adapter.
/// The Supervisor reports <c>CommandApplied</c> only on a real <c>Applied</c> from the adapter; a refusal ends the
/// delivery <c>Failed</c> with the adapter's code, which the Control Plane records as an observed
/// <c>CommandFailed</c>. It never promotes an agent claim to an observation (SPEC §11.4).
/// </para>
/// </remarks>
public sealed class SupervisorLoop(
    ILeaseClient leases,
    IRunStartClient starts,
    IRunFinishClient finishes,
    ICommandClient commands,
    IWorkerClient workers,
    IAgentRunHost host,
    WorkerControlPlaneOptions options,
    TimeProvider timeProvider,
    ILogger<SupervisorLoop> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await RegisterAtStartupAsync(stoppingToken);

        // Due at once, so the loop checks the registration before its first claim rather than trusting the startup
        // answer for a whole interval. A registration heartbeat is independent of holding a lease: an idle Supervisor
        // must stay ready to be offered one. ADR-0025.
        var nextRegistrationBeat = timeProvider.GetUtcNow();
        WorkerLease? held = null;
        Task<AgentRunCompletion>? completion = null;
        var cursor = 0L;

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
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
                    cursor = 0;
                    completion = null;

                    if (held is not null)
                    {
                        held = await StartAndReportAsync(held, stoppingToken);
                        completion = held is null ? null : host.CompletionFor(held.RunId);
                    }

                    continue;
                }

                if (completion is { IsCompleted: true })
                {
                    // The adapter ended on its own. Report the result while the lease still fences the run, so the
                    // next round can begin instead of waiting for the deadline to end work that is already done.
                    held = await FinishAndReleaseAsync(held, await completion, stoppingToken);
                    completion = null;
                    continue;
                }

                held = await RenewOrLoseAsync(held, stoppingToken);
                if (held is null)
                {
                    completion = null;
                    continue;
                }

                var (nextHeld, nextCursor) = await PollCommandsAsync(held, cursor, stoppingToken);
                held = nextHeld;
                cursor = nextCursor;

                if (held is null)
                {
                    completion = null;
                }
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
    /// Registers before the first claim and refuses to start when the Control Plane will not confirm the
    /// registration. A Supervisor that idled unregistered would look healthy while being refused every claim — the
    /// silent failure SPEC §19 LC-09 forbids. SPEC §19, ADR-0025.
    /// </summary>
    private async Task RegisterAtStartupAsync(CancellationToken stoppingToken)
    {
        var registration = await workers.RegisterAsync(WorkerState.Ready, stoppingToken);

        if (!registration.CanClaim)
        {
            logger.LogError("Could not register with the Control Plane as {Outcome}/{State}; refusing to start. SPEC §19 LC-09.", registration.Outcome, registration.State);
            throw new InvalidOperationException(
                $"Supervisor '{options.WorkerId}' could not register with the Control Plane ({registration.Outcome}, {registration.State}), so it must not start and pretend to take work (SPEC §19 LC-09).");
        }
    }

    /// <summary>
    /// Sends one registration heartbeat and reports whether the Supervisor should keep running. A beat the platform does
    /// not confirm is re-registered once; if that also fails, the caller waits rather than taking work on an unconfirmed
    /// identity. A <c>Draining</c> answer ends the loop, and an <c>Unready</c> verdict stops claiming without letting the
    /// Supervisor re-register itself ready. SPEC §19, ADR-0025.
    /// </summary>
    private async Task<RegistrationBeatOutcome> BeatRegistrationAsync(CancellationToken stoppingToken)
    {
        var state = await workers.HeartbeatAsync(stoppingToken);

        if (state is null)
        {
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
            logger.LogWarning("Control Plane marked this Supervisor Unready; taking no new work. SPEC §16.3, ADR-0025.");
            return RegistrationBeatOutcome.Unavailable;
        }

        return RegistrationBeatOutcome.Ready;
    }

    /// <summary>
    /// Starts the adapter and reports the run running. A report the Control Plane refuses or cannot confirm is not
    /// permission to keep working: the adapter is stopped and the lease released, because a run the platform does not
    /// see as running must not consume a session. A runtime that refuses to start is released the same way. The report
    /// is what lets a later reconciler end the run, so this is also the step that keeps the run from being stuck.
    /// SPEC §11.2, §11.3, §16.7.
    /// </summary>
    private async Task<WorkerLease?> StartAndReportAsync(WorkerLease held, CancellationToken stoppingToken)
    {
        var start = await host.StartAsync(
            new AgentRunAssignment
            {
                RunId = held.RunId,
                TaskId = held.TaskId,
                AttemptId = held.AttemptId,
                LeaseEpoch = held.LeaseEpoch,
                RequirementsRevision = held.RequirementsRevision,
                RepositoryUrl = held.RepositoryUrl,
                Branch = held.Branch,
                Instruction = held.Instruction,
                AttemptToken = held.AttemptToken,
                SteerKey = held.SteerKey,
            },
            stoppingToken);

        if (!start.Started)
        {
            logger.LogWarning(
                "Runtime refused to start run {RunId}: {ErrorCode} {Detail}. Releasing the run. SPEC §16.3.",
                held.RunId,
                start.ErrorCode,
                start.Detail);
            await ReleaseAsync(held);
            return null;
        }

        var outcome = await starts.ReportRunningAsync(held, stoppingToken);
        if (outcome is RunStartOutcome.Accepted)
        {
            return held;
        }

        logger.LogWarning("Run start report for {RunId} was {Outcome}; stopping the session and releasing. SPEC §11.3.", held.RunId, outcome);
        await host.StopAsync(held.RunId, CancellationToken.None);
        await ReleaseAsync(held);
        return null;
    }

    private async Task<WorkerLease?> TryClaimAsync(CancellationToken stoppingToken)
    {
        switch (await leases.ClaimAsync(stoppingToken))
        {
            case LeaseAcquisition.Acquired acquired:
                if (logger.IsEnabled(LogLevel.Information))
                {
                    logger.LogInformation("Claimed run {RunId} at epoch {LeaseEpoch}.", acquired.Lease.RunId, acquired.Lease.LeaseEpoch);
                }

                return acquired.Lease;

            case LeaseAcquisition.NothingAvailable:
                await DelayAsync(options.PollInterval, stoppingToken);
                return null;

            case LeaseAcquisition.Unavailable:
                logger.LogWarning("Control Plane unavailable; taking no new work. SPEC §19 LC-09.");
                await DelayAsync(options.PollInterval, stoppingToken);
                return null;

            case LeaseAcquisition.NotReady notReady:
                logger.LogWarning("Not offered work because this worker is {Readiness}; re-registering. SPEC §19, ADR-0025.", notReady.Reason);
                await RegisterAtStartupAsync(stoppingToken);
                await DelayAsync(options.PollInterval, stoppingToken);
                return null;

            default:
                throw new InvalidOperationException("Unhandled lease acquisition.");
        }
    }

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
                    if (!pulled.Batch.HasMore)
                    {
                        await DelayAsync(options.PollInterval, stoppingToken);
                    }

                    return (held, cursor);
                }

                return await ApplyBatchAsync(held, pulled.Batch, cursor, stoppingToken);

            case CommandPullOutcome.Fenced:
                logger.LogWarning("Lost run {RunId}: the command pull was fenced. SPEC §11.3.", held.RunId);
                await host.StopAsync(held.RunId, CancellationToken.None);
                return (null, cursor);

            case CommandPullOutcome.Unavailable:
                await DelayAsync(options.PollInterval, stoppingToken);
                return (held, cursor);

            default:
                throw new InvalidOperationException($"Unhandled pull outcome {outcome}.");
        }
    }

    /// <summary>
    /// Applies each pulled command and reports the adapter's answer. The cursor advances only past a command the
    /// Control Plane recorded, so a failed report re-offers the command rather than skipping it — at-least-once, as
    /// SPEC §16.4 requires. A permanent refusal is still reported once; the Control Plane then stops re-offering it.
    /// </summary>
    private async Task<(WorkerLease? Held, long Cursor)> ApplyBatchAsync(
        WorkerLease held,
        CommandBatch batch,
        long cursor,
        CancellationToken stoppingToken)
    {
        var advanced = cursor;

        foreach (var command in batch.Commands)
        {
            var application = await host.DispatchAsync(command.RunId, command.ToRuntimeCommand(), stoppingToken);
            var report = application.Outcome switch
            {
                CommandApplicationOutcome.Applied => CommandReport.Applied(application.Detail),
                CommandApplicationOutcome.Refused => CommandReport.Failed(
                    application.ErrorCode ?? RuntimeErrorCodes.AdapterUnavailable,
                    application.Detail),
                var other => throw new InvalidOperationException($"Unhandled command application outcome {other}."),
            };

            var outcome = await commands.AcknowledgeAsync(held, command.CommandId, report, stoppingToken);

            switch (outcome)
            {
                case CommandAcknowledgementOutcome.Accepted:
                    advanced = command.Sequence;
                    break;

                case CommandAcknowledgementOutcome.Fenced:
                    logger.LogWarning("Lost run {RunId} while reporting command {CommandId}. SPEC §11.3.", held.RunId, command.CommandId);
                    await host.StopAsync(held.RunId, CancellationToken.None);
                    return (null, advanced);

                case CommandAcknowledgementOutcome.Refused:
                case CommandAcknowledgementOutcome.Unavailable:
                    await DelayAsync(options.PollInterval, stoppingToken);
                    return (held, advanced);

                default:
                    throw new InvalidOperationException($"Unhandled acknowledgement outcome {outcome}.");
            }
        }

        return (held, advanced);
    }

    /// <summary>
    /// Reports the adapter's terminal result and gives the run up. The report is sent before the lease is released so
    /// the fence still applies; a refused or unconfirmed report is logged rather than turned into a success, and the
    /// session is stopped either way. SPEC §11.2, §11.3, §11.4.
    /// </summary>
    private async Task<WorkerLease?> FinishAndReleaseAsync(
        WorkerLease held,
        AgentRunCompletion completion,
        CancellationToken stoppingToken)
    {
        var outcome = await finishes.ReportFinishedAsync(held, completion.Outcome, stoppingToken);

        if (outcome is RunFinishOutcome.Accepted)
        {
            if (logger.IsEnabled(LogLevel.Information))
            {
                logger.LogInformation(
                    "Run {RunId} finished as {Outcome}; releasing the lease.",
                    held.RunId,
                    completion.Outcome);
            }
        }
        else
        {
            logger.LogWarning(
                "Run finish report for {RunId} was {Outcome}; stopping the session and releasing. SPEC §11.3.",
                held.RunId,
                outcome);
        }

        await host.StopAsync(held.RunId, CancellationToken.None);
        await ReleaseAsync(held);
        return null;
    }

    private async Task<WorkerLease?> RenewOrLoseAsync(WorkerLease held, CancellationToken stoppingToken)
    {
        await DelayAsync(options.HeartbeatInterval, stoppingToken);
        if (stoppingToken.IsCancellationRequested)
        {
            return held;
        }

        var (outcome, expiresAt) = await leases.HeartbeatAsync(held, stoppingToken);

        switch (outcome)
        {
            case LeaseCallOutcome.Accepted:
                return held with { ExpiresAt = expiresAt ?? held.ExpiresAt };

            case LeaseCallOutcome.Fenced:
                await host.StopAsync(held.RunId, CancellationToken.None);
                return null;

            case LeaseCallOutcome.Unavailable:
                logger.LogWarning("Control Plane unavailable while renewing lease {LeaseId}; dropping it. SPEC §19 LC-09.", held.LeaseId);
                await host.StopAsync(held.RunId, CancellationToken.None);
                return null;

            default:
                throw new InvalidOperationException($"Unhandled heartbeat outcome {outcome}.");
        }
    }

    private async Task ReleaseAsync(WorkerLease held) =>
        await leases.ReleaseAsync(held, CancellationToken.None);

    private async Task ShutdownAsync(WorkerLease? held)
    {
        await workers.RegisterAsync(WorkerState.Draining, CancellationToken.None);

        if (held is not null)
        {
            await host.StopAsync(held.RunId, CancellationToken.None);
            await leases.ReleaseAsync(held, CancellationToken.None);
        }

        await workers.DeregisterAsync(CancellationToken.None);
    }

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
