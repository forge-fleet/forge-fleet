namespace ForgeFleet.Supervisor;

/// <summary>
/// Owns the terminal lifecycle of a Pi session: graceful stop, forced process-tree kill, reaping after an exit, and the
/// single idempotent cleanup that removes the credential directory and releases handles. A failed stdout pump is
/// treated as an exit because a session the adapter can no longer hear is not live. SPEC §16.7, LLM-01.
/// </summary>
internal sealed class PiSessionReaper(
    SupervisorRuntimeOptions options,
    PiSessionRegistry registry,
    PiProcessTerminator terminator,
    PiAgentDirectory agentDirectory,
    ILogger logger)
{
    public async Task StopAsync(PiSession session, bool graceful, CancellationToken cancellationToken)
    {
        try
        {
            var process = session.Process;
            if (process is null)
            {
                return;
            }

            try
            {
                if (process.HasExited)
                {
                    return;
                }

                try
                {
                    process.StandardInput.Close();
                }
                catch (Exception exception)
                    when (exception is IOException or ObjectDisposedException or InvalidOperationException)
                {
                    // The process may have exited between HasExited and Close, or a concurrent exit handler may have
                    // disposed the handle. Either way there is nothing left to close.
                }

                if (graceful)
                {
                    using var grace = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    grace.CancelAfter(options.ShutdownGrace);
                    if (!await PiProcessTerminator.WaitForExitAsync(process, grace.Token).ConfigureAwait(false))
                    {
                        await terminator.KillAndWaitAsync(process, cancellationToken).ConfigureAwait(false);
                    }
                }
                else
                {
                    await terminator.KillAndWaitAsync(process, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (Exception exception) when (exception is ObjectDisposedException or InvalidOperationException)
            {
                // A concurrent exit/reap already released the handle.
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
        _ = ReapExitedAsync(session, "The Pi process exited.");
    }

    public async Task ReapFailedAsync(PiSession session, Exception? failure)
    {
        if (!session.TryBeginExit())
        {
            return;
        }

        session.MarkFinished();
        if (session.Process is { } process)
        {
            // Nothing drains the child's stdout any more, so leaving it alive only strands the process tree.
            PiProcessTerminator.KillProcessTree(process);
        }

        var reason = failure is null
            ? "The Pi RPC output stream ended."
            : $"The Pi RPC output stream failed: {failure.Message}";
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
                registry.RememberFinished(session.Id, cleanup, session.SnapshotRetainedEvents());
            }
        }
    }

    private async Task CleanupAsync(PiSession session, string reason)
    {
        session.MarkFinished();
        await session.Lifetime.CancelAsync().ConfigureAwait(false);
        session.FailPending(reason);
        session.Events.Writer.TryComplete();
        await session.WaitForPumpsAsync().ConfigureAwait(false);

        agentDirectory.Delete(session.AgentDirectory);
        session.DisposeResources();
    }
}
