namespace ForgeFleet.Supervisor;

/// <summary>
/// Owns the terminal lifecycle of a Pi session: graceful stop, forced process-tree kill, reaping after an exit, and the
/// single idempotent cleanup that removes the credential directory and releases handles. A failed stdout pump is
/// treated as an exit because a session the adapter can no longer hear is not live. SPEC §16.7, LLM-01.
/// </summary>
internal sealed class PiSessionReaper(
    PiSessionRegistry registry,
    PiProcessTerminator terminator,
    PiAgentDirectory agentDirectory,
    ILogger logger)
{
    public async Task StopAsync(PiSession session, bool graceful, CancellationToken cancellationToken)
    {
        try
        {
            var transport = session.Transport;
            if (transport is null)
            {
                return;
            }

            try
            {
                if (transport.HasExited)
                {
                    return;
                }

                // Closing stdin is the graceful half: Pi sees EOF and finishes its turn. The bridge treats the same
                // half-close as the Supervisor being done. SPEC §16.7.
                transport.CloseInput();

                await terminator.StopAsync(session, transport, graceful, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is ObjectDisposedException or InvalidOperationException)
            {
                // A concurrent exit/reap already released the transport.
            }
        }
        finally
        {
            await session.RunCleanupAsync(() => CleanupAsync(session, "The Pi session stopped."))
                .ConfigureAwait(false);
        }
    }

    public void OnProcessExited(PiSession session)
    {
        if (!session.TryBeginExit())
        {
            return;
        }

        session.MarkFinished();
        session.MarkExited(session.Transport?.ExitCode, "The Pi process exited.");
        _ = ReapExitedAsync(session, "The Pi process exited.");
    }

    public async Task ReapFailedAsync(PiSession session, Exception? failure)
    {
        if (!session.TryBeginExit())
        {
            return;
        }

        session.MarkFinished();
        var reason = failure is null
            ? "The Pi RPC output stream ended."
            : $"The Pi RPC output stream failed: {failure.Message}";

        if (session.Transport is { } transport)
        {
            // Nothing drains the transport any more, so leaving the session alive only strands its process tree.
            transport.Kill();

            // Killing is what ends a process the pump can no longer hear. Waiting for it is what makes the result
            // observable, so a Pi that exited with a code is not reported as an unknown failure by the cleanup path.
            // A transport that cannot report a code still yields null, which the Supervisor maps to Failed.
            await transport.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            session.MarkExited(session.ExitCode ?? transport.ExitCode, reason);
        }
        else
        {
            session.MarkExited(null, reason);
        }

        await ReapExitedAsync(session, reason).ConfigureAwait(false);
    }

    private async Task ReapExitedAsync(PiSession session, string reason)
    {
        // The exit handler is the only path that sees a process leave on its own. Move the session out of the live
        // table immediately, keep its cleanup task and event channel for a late stop or event subscription, and
        // retain only a bounded history of ids. A process handle is disposed by the cleanup, so neither the table nor
        // the handle grows with each exit.
        var cleanup = session.RunCleanupAsync(() => CleanupAsync(session, reason));
        var published = registry.RemoveIfCurrentAndRemember(session, cleanup);

        try
        {
            await cleanup.ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "The Pi session's exit cleanup failed; the process and directory may remain.");
        }
        finally
        {
            // The first snapshot was published before cleanup so status never sees the id as unknown mid-exit.
            // Refresh it after the pumps stop; records drained in that window belong in the tail, not only in the
            // channel that is about to be released. A session that never reached registry.Add (a failed start whose
            // child exits during the handshake) must not consume a finished-history slot for an id no caller saw.
            if (published)
            {
                registry.RememberFinished(session.Id, cleanup, session.SnapshotRetainedEvents(), session.ExitTask);
            }
        }
    }

    private async Task CleanupAsync(PiSession session, string reason)
    {
        session.MarkFinished();

        // A stop that reached here has reaped the process and can still read its exit code, so the waiting Supervisor
        // learns whether the adapter really completed. A natural exit already published its result; this is idempotent.
        session.MarkExited(session.Transport?.ExitCode, reason);
        await session.Lifetime.CancelAsync().ConfigureAwait(false);
        session.FailPending(reason);
        session.Events.Writer.TryComplete();
        await session.WaitForPumpsAsync().ConfigureAwait(false);

        agentDirectory.Delete(session.AgentDirectory);
        session.DisposeResources();
    }
}
