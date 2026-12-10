using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.Channels;
using ForgeFleet.Contracts.Runtime;

namespace ForgeFleet.Supervisor;

/// <summary>
/// The mutable state of one Pi RPC session: its child process, bounded event relay, pending command replies, and the
/// one idempotent cleanup that releases those resources. Protocol and lifecycle decisions stay outside this type so a
/// session remains a state holder rather than a second adapter. SPEC §16.7.
/// </summary>
internal sealed class PiSession(string id, string agentDirectory)
{
    /// <summary>
    /// A relay with no production reader must not grow with the agent's output. Once the bound is reached the oldest
    /// buffered event is dropped and counted, so a late consumer sees a bounded tail rather than unbounded memory.
    /// </summary>
    public const int MaxBufferedEvents = 1024;

    private readonly Lock _cleanupGate = new();
    private Task _stdoutPump = Task.CompletedTask;
    private Task _stderrPump = Task.CompletedTask;
    private Task? _cleanup;
    private Process? _process;
    private int _finished;
    private int _exitHandled;
    private int _droppedEvents;

    public string Id { get; } = id;

    public string AgentDirectory { get; } = agentDirectory;

    public Channel<RuntimeEvent> Events { get; } = Channel.CreateBounded<RuntimeEvent>(
        new BoundedChannelOptions(MaxBufferedEvents)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = false,
            SingleWriter = true,
        });

    public ConcurrentDictionary<string, TaskCompletionSource<PiRpcResponse>> Pending { get; } =
        new(StringComparer.Ordinal);

    public SemaphoreSlim WriteLock { get; } = new(1, 1);

    public CancellationTokenSource Lifetime { get; } = new();

    public Process? Process => Volatile.Read(ref _process);

    public bool HasFinished => Volatile.Read(ref _finished) != 0;

    public void Attach(Process process, Func<PiSession, Task> startStdout, Func<PiSession, Task> startStderr)
    {
        Volatile.Write(ref _process, process);
        _stdoutPump = startStdout(this);
        _stderrPump = startStderr(this);
    }

    public void MarkFinished() => Interlocked.Exchange(ref _finished, 1);

    public bool TryBeginExit() => Interlocked.Exchange(ref _exitHandled, 1) == 0;

    public int RecordDroppedEvent() => Interlocked.Increment(ref _droppedEvents);

    public void FailPending(string detail)
    {
        foreach (var pending in Pending)
        {
            pending.Value.TrySetException(new IOException(detail));
        }

        Pending.Clear();
    }

    public Task WaitForPumpsAsync() => Task.WhenAll(_stdoutPump, _stderrPump);

    public Task CleanupTask
    {
        get
        {
            lock (_cleanupGate)
            {
                return _cleanup ?? Task.CompletedTask;
            }
        }
    }

    public Task RunCleanupAsync(Func<Task> cleanup)
    {
        lock (_cleanupGate)
        {
            return _cleanup ??= cleanup();
        }
    }

    public void DisposeProcess() => Interlocked.Exchange(ref _process, null)?.Dispose();

    public void DisposeResources()
    {
        WriteLock.Dispose();
        Lifetime.Dispose();
        DisposeProcess();
    }
}
