using System.Collections.Concurrent;
using System.Threading.Channels;
using ForgeFleet.Contracts.Runtime;

namespace ForgeFleet.Supervisor;

/// <summary>
/// The mutable state of one Pi RPC session: its child process, bounded event relay, pending command replies, and the
/// one idempotent cleanup that releases those resources. Protocol and lifecycle decisions stay outside this type so a
/// session remains a state holder rather than a second adapter. SPEC §16.7.
/// </summary>
internal sealed class PiSession(string id, string agentDirectory, PiSteerChannel? steerChannel = null)
{
    /// <summary>
    /// A relay with no production reader must not grow with the agent's output. Once the bound is reached the oldest
    /// buffered event is dropped and counted, so a late consumer sees a bounded tail rather than unbounded memory.
    /// </summary>
    public const int MaxBufferedEvents = 1024;

    /// <summary>
    /// A finished session is retained for a late event subscription, so it keeps only a small copied tail instead of
    /// the relay channel. The cap is deliberately smaller than <see cref="MaxBufferedEvents"/>: 64 finished sessions
    /// multiply whatever each one keeps, and the durable event log has no consumer here yet.
    /// </summary>
    public const int MaxRetainedEvents = 256;

    /// <summary>
    /// The retained tail is also bounded by payload size. A single event is always kept even when it exceeds this
    /// bound, so the newest completion record cannot disappear from a late subscriber's stream.
    /// </summary>
    public const int MaxRetainedEventChars = 2 * 1024 * 1024;

    private const int NoExitCode = int.MinValue;

    private readonly Lock _cleanupGate = new();
    private readonly Lock _tailGate = new();
    private readonly TaskCompletionSource<RuntimeSessionExit> _exit =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Queue<RuntimeEvent> _tail = new();
    private Task _stdoutPump = Task.CompletedTask;
    private Task _stderrPump = Task.CompletedTask;
    private Task? _cleanup;
    private PiTransport? _transport;
    private int _finished;
    private int _exitHandled;
    private int _exitObserved;
    private int _exitCode = NoExitCode;
    private int _droppedEvents;
    private int _malformedRecords;
    private int _tailChars;

    public string Id { get; } = id;

    public string AgentDirectory { get; } = agentDirectory;

    /// <summary>
    /// The loopback extension for this session, when one was launched. It is a live capability, not a configured
    /// constant: <see cref="SupportsImmediateSteering"/> is true only after the extension's health check accepted
    /// the attempt's key. SPEC §16.3, ADR-0043.
    /// </summary>
    public PiSteerChannel? SteerChannel { get; } = steerChannel;

    public bool SupportsImmediateSteering => SteerChannel is { IsReachable: true };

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

    /// <summary>
    /// The byte transport this session speaks JSONL over: a child's pipes in-container, or the Pod loopback bridge in
    /// the sidecar shape. The protocol layer never sees which one. SPEC §16.7, ADR-0045.
    /// </summary>
    public PiTransport? Transport => Volatile.Read(ref _transport);

    public bool HasFinished => Volatile.Read(ref _finished) != 0;

    public void Attach(PiTransport transport, Func<PiSession, Task> startStdout, Func<PiSession, Task> startStderr)
    {
        Volatile.Write(ref _transport, transport);
        _stdoutPump = startStdout(this);
        _stderrPump = startStderr(this);
    }

    public void MarkFinished() => Interlocked.Exchange(ref _finished, 1);

    /// <summary>
    /// The adapter's terminal result task. It completes once, when the process exits, the stdout pump fails, or a stop
    /// ends the session, so a Supervisor waiting on it cannot miss an exit that happened before it subscribed.
    /// SPEC §11.2, §11.4.
    /// </summary>
    public Task<RuntimeSessionExit> ExitTask => _exit.Task;

    /// <summary>The exit code the transport or the bridge reported, or <see langword="null"/> when none was observed.</summary>
    public int? ExitCode
    {
        get
        {
            var code = Volatile.Read(ref _exitCode);
            return code == NoExitCode ? null : code;
        }
    }

    /// <summary>
    /// Records an exit code without completing the session, because a bridge reports it just before the stream closes
    /// and the reaper is what publishes the terminal result. A later record wins, so a record the agent forges before
    /// its own exit cannot outlast the bridge's real result. SPEC §11.4.
    /// </summary>
    public void RecordExitCode(int? exitCode)
    {
        if (exitCode is not { } code)
        {
            return;
        }

        Volatile.Write(ref _exitCode, code);
    }

    /// <summary>
    /// Publishes the session's one terminal result. The first caller wins, so a natural exit, a failed pump, and an
    /// explicit stop cannot report three different results for one session. SPEC §11.2, §11.4.
    /// </summary>
    public void MarkExited(int? exitCode, string? detail)
    {
        RecordExitCode(exitCode);

        if (Interlocked.Exchange(ref _exitObserved, 1) == 0)
        {
            _exit.TrySetResult(new RuntimeSessionExit(ExitCode, detail));
        }
    }

    public bool TryBeginExit() => Interlocked.Exchange(ref _exitHandled, 1) == 0;

    public int RecordDroppedEvent() => Interlocked.Increment(ref _droppedEvents);

    public int RecordMalformedRecord() => Interlocked.Increment(ref _malformedRecords);

    public void RecordRetainedEvent(RuntimeEvent runtimeEvent)
    {
        lock (_tailGate)
        {
            _tail.Enqueue(runtimeEvent);
            _tailChars += runtimeEvent.Payload?.Length ?? 0;

            while (_tail.Count > MaxRetainedEvents
                   || (_tail.Count > 1 && _tailChars > MaxRetainedEventChars))
            {
                var dropped = _tail.Dequeue();
                _tailChars -= dropped.Payload?.Length ?? 0;
            }
        }
    }

    public IReadOnlyList<RuntimeEvent> SnapshotRetainedEvents()
    {
        lock (_tailGate)
        {
            return _tail.ToArray();
        }
    }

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

    public void DisposeTransport() => Interlocked.Exchange(ref _transport, null)?.Dispose();

    public void DisposeResources()
    {
        WriteLock.Dispose();
        Lifetime.Dispose();
        DisposeTransport();
    }
}
