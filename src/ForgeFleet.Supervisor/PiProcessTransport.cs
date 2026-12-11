using System.Diagnostics;

namespace ForgeFleet.Supervisor;

/// <summary>
/// The original transport: Pi as a child of the Supervisor with its stdio pipes. It is kept as the in-container shape
/// for local runs and for the adapter's protocol tests, while the sidecar Pod uses <see cref="PiBridgeTransport"/>.
/// SPEC §16.7, ADR-0045.
/// </summary>
internal sealed class PiProcessTransport : PiTransport
{
    private readonly Process _process;

    public PiProcessTransport(Process process)
    {
        _process = process;
        _process.EnableRaisingEvents = true;
        _process.Exited += (_, _) => SignalExited();
    }

    public override Stream Input => _process.StandardInput.BaseStream;

    public override Stream Output => _process.StandardOutput.BaseStream;

    public override Stream? Error => _process.StandardError.BaseStream;

    public override bool HasExited
    {
        get
        {
            try
            {
                return _process.HasExited;
            }
            catch (Exception exception) when (exception is ObjectDisposedException or InvalidOperationException)
            {
                // A released handle means the process is gone from this adapter's point of view.
                return true;
            }
        }
    }

    public override int? ExitCode
    {
        get
        {
            try
            {
                return _process.HasExited ? _process.ExitCode : null;
            }
            catch (Exception exception) when (exception is ObjectDisposedException or InvalidOperationException)
            {
                // A released handle means this adapter can no longer observe the result.
                return null;
            }
        }
    }

    public override void CloseInput()
    {
        try
        {
            _process.StandardInput.Close();
        }
        catch (Exception exception)
            when (exception is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // The process may have exited between a liveness check and this call, or a concurrent exit handler may
            // have disposed the handle. Either way there is nothing left to close.
        }
    }

    public override void Kill() => KillTree(_process);

    public override Task WaitForExitAsync(CancellationToken cancellationToken) =>
        WaitForProcessExitAsync(_process, cancellationToken);

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _process.Dispose();
        }
    }

    private static void KillTree(Process process)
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

    private static async Task WaitForProcessExitAsync(Process process, CancellationToken cancellationToken)
    {
        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is ObjectDisposedException or InvalidOperationException)
        {
            // Another path already reaped or released the process.
        }
    }
}
