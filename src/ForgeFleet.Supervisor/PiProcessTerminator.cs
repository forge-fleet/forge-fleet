using System.Diagnostics;

namespace ForgeFleet.Supervisor;

/// <summary>
/// Bounds process termination so a stop cannot wait forever. A kill that does not take logs the pid, which is
/// recoverable state; it never logs the workspace or credential path. SPEC §16.7.
/// </summary>
internal sealed class PiProcessTerminator(SupervisorRuntimeOptions options, ILogger logger)
{
    public static bool HasExited(PiSession session, out Exception? error)
    {
        error = null;
        var process = session.Process;
        if (process is null)
        {
            return true;
        }

        try
        {
            return process.HasExited;
        }
        catch (Exception exception) when (exception is ObjectDisposedException or InvalidOperationException)
        {
            error = exception;
            return true;
        }
    }

    public static void KillProcessTree(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception exception)
            when (exception is InvalidOperationException or NotSupportedException or ObjectDisposedException)
        {
            // The process already exited or its handle was released; there is no tree left to kill.
        }
        catch (AggregateException)
        {
            // Process.Kill(entireProcessTree: true) aggregates a child that disappeared while the tree was being
            // enumerated. The process is already gone, which is the outcome this call wanted.
        }
    }

    public static async Task<bool> WaitForExitAsync(Process process, CancellationToken cancellationToken)
    {
        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception exception) when (exception is ObjectDisposedException or InvalidOperationException)
        {
            // Another path already reaped or released the process.
            return true;
        }
    }

    public async Task KillAndWaitAsync(Process process, CancellationToken cancellationToken)
    {
        var processId = ProcessIdOrNull(process);
        KillProcessTree(process);

        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        wait.CancelAfter(options.ShutdownGrace);
        if (!await WaitForExitAsync(process, wait.Token).ConfigureAwait(false))
        {
            // The pid is recoverable state for an operator; the workspace path is not logged.
            logger.LogWarning(
                "The Pi process {PiProcessId} did not exit within {ShutdownGrace} after Kill; continuing cleanup rather than waiting forever.",
                processId,
                options.ShutdownGrace);
        }
    }

    private static int? ProcessIdOrNull(Process process)
    {
        try
        {
            return process.Id;
        }
        catch (Exception exception)
            when (exception is InvalidOperationException or NotSupportedException or ObjectDisposedException)
        {
            return null;
        }
    }
}
