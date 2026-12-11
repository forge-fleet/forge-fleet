namespace ForgeFleet.Supervisor;

/// <summary>
/// The byte transport beneath <see cref="PiRpcConnection"/>. A Pi session is one duplex stream of JSONL records whether
/// Pi is a child of this process or a child of the bridge in the agent container, so the protocol layer depends on this
/// abstraction and not on a <see cref="System.Diagnostics.Process"/>. SPEC §16.7, ADR-0045.
/// </summary>
/// <remarks>
/// <see cref="Kill"/> is deliberately transport-specific: a child process is killed as a tree, while a bridge session
/// is ended by closing the socket, because the bridge owns the process group and reaps it. Neither reports success, so
/// a caller must always follow a kill with <see cref="WaitForExitAsync"/>.
/// </remarks>
internal abstract class PiTransport : IDisposable
{
    private int _exited;

    /// <summary>The stream records are written to (Pi's stdin).</summary>
    public abstract Stream Input { get; }

    /// <summary>The stream records are read from (Pi's stdout).</summary>
    public abstract Stream Output { get; }

    /// <summary>Pi's diagnostic stream, or <see langword="null"/> when the transport has no separate one.</summary>
    public abstract Stream? Error { get; }

    /// <summary>Whether the session's process is known to have ended.</summary>
    public abstract bool HasExited { get; }

    /// <summary>
    /// The process exit code once <see cref="HasExited"/> is true, or <see langword="null"/> when the transport cannot
    /// observe one. A bridge reports it through the session's record because its own process outlives Pi.
    /// SPEC §11.2, §11.4.
    /// </summary>
    public virtual int? ExitCode => null;

    /// <summary>Raised once when the session's process ends on its own.</summary>
    public event EventHandler? Exited;

    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Ends the session's stdin so Pi can finish its current turn and exit. On the bridge this half-closes the socket,
    /// which is how the bridge learns the Supervisor is done. SPEC §16.7.
    /// </summary>
    public abstract void CloseInput();

    /// <summary>
    /// Forces the session to end. A child process tree is killed; a bridge session closes the socket, which makes the
    /// bridge kill the process group it leads. ADR-0045.
    /// </summary>
    public abstract void Kill();

    /// <summary>Waits for the session's process to end, or throws <see cref="OperationCanceledException"/>.</summary>
    public abstract Task WaitForExitAsync(CancellationToken cancellationToken);

    /// <summary>Signals the transport's one exit to <see cref="Exited"/> and <see cref="HasExited"/>.</summary>
    protected void SignalExited()
    {
        if (Interlocked.Exchange(ref _exited, 1) == 0)
        {
            Exited?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>Releases the transport's handles. Called once from <see cref="Dispose"/>.</summary>
    protected abstract void Dispose(bool disposing);
}
