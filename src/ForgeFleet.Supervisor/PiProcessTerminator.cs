namespace ForgeFleet.Supervisor;

/// <summary>
/// Bounds process termination so a stop cannot wait forever. A kill that does not take logs the session, which is
/// recoverable state; it never logs the workspace or a credential path. SPEC §16.7.
/// </summary>
/// <remarks>
/// What "kill" means belongs to the transport: a child process is killed as a tree, and a bridge session is ended by
/// closing its socket, because the bridge inside the agent container owns Pi's process group. ADR-0045.
/// </remarks>
internal sealed class PiProcessTerminator(SupervisorRuntimeOptions options, ILogger logger)
{
    /// <summary>
    /// Waits up to <see cref="SupervisorRuntimeOptions.ShutdownGrace"/> for a graceful exit, then kills the session.
    /// The grace deadline is bounded here rather than by the caller, so a transport that never reports EOF cannot hang
    /// a stop.
    /// </summary>
    public async Task StopAsync(PiSession session, PiTransport transport, bool graceful, CancellationToken cancellationToken)
    {
        if (graceful)
        {
            using var grace = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            grace.CancelAfter(options.ShutdownGrace);
            if (await WaitForExitAsync(transport, grace.Token).ConfigureAwait(false))
            {
                return;
            }
        }

        await KillAndWaitAsync(session, transport, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Kills the session and waits a bounded time for it to disappear. A transport that never reports its exit still
    /// lets the caller continue cleanup: the credential directory must not survive a detached reap. SPEC §16.7.
    /// </summary>
    public async Task KillAndWaitAsync(PiSession session, PiTransport transport, CancellationToken cancellationToken)
    {
        transport.Kill();

        using var kill = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        kill.CancelAfter(options.ShutdownGrace);
        if (!await WaitForExitAsync(transport, kill.Token).ConfigureAwait(false))
        {
            // The session id is recoverable state for an operator; the workspace path is not logged.
            logger.LogWarning(
                "The Pi process for session {SessionId} did not exit within {ShutdownGrace} after Kill; continuing cleanup rather than waiting forever.",
                session.Id,
                options.ShutdownGrace);
        }
    }

    private static async Task<bool> WaitForExitAsync(PiTransport transport, CancellationToken cancellationToken)
    {
        try
        {
            await transport.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }
}
