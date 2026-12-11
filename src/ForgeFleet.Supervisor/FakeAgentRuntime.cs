using System.Globalization;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.Contracts.Runtime;

namespace ForgeFleet.Supervisor;

/// <summary>
/// A deterministic <see cref="IAgentRuntime"/> for proving the Supervisor's contract without a model, a Job, or a
/// cluster. It advertises Queueing only, so an <c>Immediate</c> steer is a genuine capability refusal, and it records
/// every instruction it accepts in a queue log a test can read — so "the unsupported mode never reached the adapter's
/// queue" is an observation, not an assumption. SPEC §16.3, §16.7, LC-02.
/// </summary>
/// <remarks>
/// This is not a Copilot adapter and proves nothing about Copilot's behaviour. It exists to verify capability
/// refusal, command application, and the status the Supervisor reports before a real engine can hide a bug in them.
/// </remarks>
public sealed class FakeAgentRuntime : IAgentRuntime
{
    private readonly Lock _gate = new();
    private readonly List<AgentInstruction> _queue = [];
    private readonly Dictionary<string, AgentRunState> _sessions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Channel<RuntimeEvent>> _events = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TaskCompletionSource<RuntimeSessionExit>> _exits = new(StringComparer.Ordinal);
    private int _nextSession;

    /// <summary>
    /// The capabilities this fake advertises. Immediate steering is off on purpose so the LC-02 refusal is exercised
    /// with a mode a real CLI-only adapter also cannot honour. SPEC §16.7.
    /// </summary>
    public static RuntimeCapabilities AdvertisedCapabilities { get; } = new()
    {
        SupportsQueueing = true,
        SupportsAbortTurn = true,
        // Not advertised: the Supervisor's only pause path is a command it refuses, because IAgentRuntime has no
        // pause operation. Claiming safe pause here would be a capability the composition cannot honour (SPEC §16.3).
        SupportsSafePause = false,
        SupportsStructuredEvents = true,
    };

    public RuntimeCapabilities Capabilities => AdvertisedCapabilities;

    /// <summary>
    /// Every steering instruction this adapter accepted, in order. Empty after an unsupported mode. A method rather
    /// than a property so a caller cannot mistake a fresh copy for live state (S2365).
    /// </summary>
    public IReadOnlyList<AgentInstruction> QueuedInstructions()
    {
        lock (_gate)
        {
            return [.. _queue];
        }
    }

    /// <summary>The abort results this adapter returned, so a test can prove none claims billing stopped.</summary>
    public List<RuntimeAbort> Aborts { get; } = [];

    /// <summary>The task each session was started with, so a test can prove the attempt token reached the adapter.</summary>
    public List<AgentTask> StartedTasks { get; } = [];

    public Task<RuntimeSession> StartAsync(AgentTask task, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(task);

        lock (_gate)
        {
            StartedTasks.Add(task);
            var sessionId = $"fake-session-{++_nextSession}";
            _sessions[sessionId] = AgentRunState.Running;
            _events[sessionId] = Channel.CreateUnbounded<RuntimeEvent>();
            _exits[sessionId] = new TaskCompletionSource<RuntimeSessionExit>(
                TaskCreationOptions.RunContinuationsAsynchronously);

            // A session event is the Supervisor's observation of its own action, not the agent's claim.
            _events[sessionId].Writer.TryWrite(new RuntimeEvent(
                RuntimeEventSource.Supervisor,
                "SessionStarted",
                DateTimeOffset.UtcNow,
                task.RunId.ToString(CultureInfo.InvariantCulture)));

            return Task.FromResult(new RuntimeSession(sessionId, Capabilities));
        }
    }

    public Task<DeliveryResult> SteerAsync(
        string sessionId,
        AgentInstruction instruction,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(instruction);

        if (!Capabilities.Supports(instruction.Mode))
        {
            // An explicit capability error, never a downgrade to the queue. The instruction must not enter the
            // queue log, which is what proves no silent substitution happened. SPEC §16.3, LC-02.
            return Task.FromResult(new DeliveryResult(
                DeliveryStatus.Rejected,
                $"This runtime does not support steering mode '{instruction.Mode}'.",
                RuntimeErrorCodes.UnsupportedDeliveryMode));
        }

        lock (_gate)
        {
            if (!_sessions.ContainsKey(sessionId))
            {
                return Task.FromResult(new DeliveryResult(
                    DeliveryStatus.Failed,
                    $"No session '{sessionId}' is running.",
                    RuntimeErrorCodes.AdapterUnavailable));
            }

            _queue.Add(instruction);
        }

        return Task.FromResult(new DeliveryResult(DeliveryStatus.Applied, "Queued for the next safe point."));
    }

    public Task<RuntimeAbort> AbortTurnAsync(string sessionId, CancellationToken cancellationToken)
    {
        var result = RuntimeAbort.Stopped("The fake turn was stopped. The provider may still be billing (LLM-04).");

        lock (_gate)
        {
            Aborts.Add(result);
        }

        return Task.FromResult(result);
    }

    public Task<RuntimeStatus> GetStatusAsync(string sessionId, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return Task.FromResult(_sessions.TryGetValue(sessionId, out var state)
                ? new RuntimeStatus(state)
                : new RuntimeStatus(
                    AgentRunState.Finished,
                    $"No session '{sessionId}' is running; it never existed or was already stopped.",
                    SessionKnown: false));
        }
    }

    /// <summary>
    /// A session that has not ended waits; a session that was stopped or expired completes with its recorded result.
    /// The fake never invents a successful exit: a test that wants <c>Completed</c> calls <see cref="EndSession"/>
    /// with exit code zero. SPEC §11.2, §11.4.
    /// </summary>
    public async Task<RuntimeSessionExit> WaitForExitAsync(string sessionId, CancellationToken cancellationToken)
    {
        TaskCompletionSource<RuntimeSessionExit>? exit;
        lock (_gate)
        {
            _exits.TryGetValue(sessionId, out exit);
        }

        return exit is null
            ? new RuntimeSessionExit(null, $"No session '{sessionId}' is running.")
            : await exit.Task.WaitAsync(cancellationToken);
    }

    /// <summary>
    /// Ends a session as the adapter would when its process exits, with the code the Supervisor must map. A zero
    /// exit is <c>Completed</c>; anything else, or <see langword="null"/> for an unknown result, is <c>Failed</c>.
    /// SPEC §11.2, §11.4.
    /// </summary>
    public void EndSession(string sessionId, int? exitCode = 0, string? detail = null)
    {
        lock (_gate)
        {
            if (_sessions.ContainsKey(sessionId))
            {
                _sessions[sessionId] = AgentRunState.Finished;
            }

            if (_exits.TryGetValue(sessionId, out var exit))
            {
                exit.TrySetResult(new RuntimeSessionExit(exitCode, detail ?? "The fake session ended."));
            }
        }
    }

    public async IAsyncEnumerable<RuntimeEvent> EventsAsync(
        string sessionId,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        Channel<RuntimeEvent> channel;
        lock (_gate)
        {
            if (!_events.TryGetValue(sessionId, out var found))
            {
                yield break;
            }

            channel = found;
        }

        await foreach (var runtimeEvent in channel.Reader.ReadAllAsync(cancellationToken))
        {
            yield return runtimeEvent;
        }
    }

    /// <summary>
    /// Makes the adapter report something about the run, labelled <see cref="RuntimeEventSource.Agent"/> because it is
    /// the agent's claim. The Supervisor must relay it as self-reported and never re-label it
    /// <see cref="RuntimeEventSource.Supervisor"/>; a test uses this to prove the two are distinguishable.
    /// SPEC §11.4, §16.11.
    /// </summary>
    public void EmitAgentEvent(string sessionId, string type, string? payload = null)
    {
        lock (_gate)
        {
            if (_events.TryGetValue(sessionId, out var channel))
            {
                channel.Writer.TryWrite(new RuntimeEvent(
                    RuntimeEventSource.Agent,
                    type,
                    DateTimeOffset.UtcNow,
                    payload));
            }
        }
    }

    public Task StopSessionAsync(string sessionId, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            _sessions.Remove(sessionId);
            if (_events.Remove(sessionId, out var channel))
            {
                channel.Writer.TryComplete();
            }

            if (_exits.Remove(sessionId, out var exit))
            {
                // An explicit stop is not a successful adapter result. Completing the waiter keeps a test from
                // hanging if it asks for the exit after stopping, while the null code maps to Failed.
                exit.TrySetResult(new RuntimeSessionExit(null, "The fake session was stopped."));
            }
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Drops a session's state while leaving the Supervisor's run-to-session map intact, so a test can exercise the
    /// adapter's "I no longer know this id" answer through the host instead of only at the adapter boundary.
    /// </summary>
    public void ExpireSession(string sessionId)
    {
        lock (_gate)
        {
            _sessions.Remove(sessionId);
            if (_exits.TryGetValue(sessionId, out var exit))
            {
                // The adapter no longer knows the session, so it cannot prove a successful exit. A loop observing
                // this reports Failed rather than waiting forever for a result that will never arrive.
                exit.TrySetResult(new RuntimeSessionExit(null, $"The adapter no longer knows session '{sessionId}'."));
            }
        }
    }

    /// <summary>
    /// Whether a session is still open. A test asserts this is false after the host stops a run, which is the evidence
    /// that the stop path reaches the adapter rather than only the Supervisor's own dictionary (S2365: a method, since
    /// it observes live state).
    /// </summary>
    public bool HasSession(string sessionId)
    {
        lock (_gate)
        {
            return _sessions.ContainsKey(sessionId);
        }
    }
}
