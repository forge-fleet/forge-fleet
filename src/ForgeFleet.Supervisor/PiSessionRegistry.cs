using System.Threading.Channels;
using ForgeFleet.Contracts.Runtime;

namespace ForgeFleet.Supervisor;

/// <summary>
/// A completed session kept only long enough for a late status, stop, event subscription, or exit wait to observe it.
/// </summary>
internal sealed record FinishedPiSession(Task Cleanup, IReadOnlyList<RuntimeEvent> Events, Task<RuntimeSessionExit> Exit);

/// <summary>
/// The event source for one id: a live session's channel or the copied tail retained after the session finished.
/// </summary>
internal sealed record PiEventSubscription(
    ChannelReader<RuntimeEvent>? Live,
    IReadOnlyList<RuntimeEvent>? Retained);

/// <summary>
/// Owns the live-session and finished-session tables. The two tables are updated under one lock so a session cannot be
/// observed as both live and finished, and the finished history is bounded so a long-lived Supervisor does not retain
/// one entry per session. SPEC §16.7.
/// </summary>
internal sealed class PiSessionRegistry
{
    private const int MaxFinishedSessions = 64;

    private readonly Lock _gate = new();
    private readonly Dictionary<string, PiSession> _sessions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FinishedPiSession> _finishedSessions = new(StringComparer.Ordinal);

    public void Add(PiSession session)
    {
        lock (_gate)
        {
            // The id is minted by the adapter, so a collision would be a bug rather than a Pi response. Add keeps
            // that failure explicit instead of silently replacing a live session.
            _sessions.Add(session.Id, session);
        }
    }

    public PiSession? Find(string sessionId)
    {
        lock (_gate)
        {
            return _sessions.GetValueOrDefault(sessionId);
        }
    }

    public PiEventSubscription? FindEvents(string sessionId)
    {
        lock (_gate)
        {
            if (_sessions.TryGetValue(sessionId, out var session))
            {
                return new PiEventSubscription(session.Events.Reader, Retained: null);
            }

            return _finishedSessions.TryGetValue(sessionId, out var finished)
                ? new PiEventSubscription(Live: null, finished.Events)
                : null;
        }
    }

    /// <summary>Whether any live session currently has a reachable extension channel. Used for the adapter's
    /// process-wide capability advertisement, which must follow the sessions rather than a configured constant.</summary>
    public bool HasImmediateSteering()
    {
        lock (_gate)
        {
            return _sessions.Values.Any(session => session.SupportsImmediateSteering);
        }
    }

    /// <summary>
    /// The session's terminal-result task, live or finished. A caller that subscribed while the session was live has
    /// the task already; this lets a later observer reach the same result instead of treating a known finished id as
    /// unknown. SPEC §16.7.
    /// </summary>
    public Task<RuntimeSessionExit>? FindExit(string sessionId)
    {
        lock (_gate)
        {
            if (_sessions.TryGetValue(sessionId, out var session))
            {
                return session.ExitTask;
            }

            return _finishedSessions.TryGetValue(sessionId, out var finished) ? finished.Exit : null;
        }
    }

    public bool IsFinished(string sessionId)
    {
        lock (_gate)
        {
            return _finishedSessions.ContainsKey(sessionId);
        }
    }

    public bool TryTakeForStop(
        string sessionId,
        out PiSession? session,
        out FinishedPiSession? finished)
    {
        lock (_gate)
        {
            _sessions.Remove(sessionId, out session);
            _finishedSessions.Remove(sessionId, out finished);
            return session is not null || finished is not null;
        }
    }

    /// <summary>
    /// Removes a live session and records its cleanup in one lock, so a concurrent stop either sees the live session
    /// or the finished one. Returns false when another path already removed it.
    /// </summary>
    public bool RemoveIfCurrentAndRemember(PiSession session, Task cleanup)
    {
        lock (_gate)
        {
            if (!_sessions.TryGetValue(session.Id, out var current) || !ReferenceEquals(current, session))
            {
                return false;
            }

            _sessions.Remove(session.Id);
            RememberFinishedLocked(session.Id, cleanup, session.SnapshotRetainedEvents(), session.ExitTask);
            return true;
        }
    }

    public void RememberFinished(
        string sessionId,
        Task cleanup,
        IReadOnlyList<RuntimeEvent> events,
        Task<RuntimeSessionExit> exit)
    {
        lock (_gate)
        {
            RememberFinishedLocked(sessionId, cleanup, events, exit);
        }
    }

    private void RememberFinishedLocked(
        string sessionId,
        Task cleanup,
        IReadOnlyList<RuntimeEvent> events,
        Task<RuntimeSessionExit> exit)
    {
        _finishedSessions[sessionId] = new FinishedPiSession(cleanup, events, exit);
        while (_finishedSessions.Count > MaxFinishedSessions)
        {
            // The dictionary is the only history structure, so there is no parallel queue to leak. With at most 65
            // entries, taking the first key is cheaper than maintaining a second ordering structure.
            _finishedSessions.Remove(_finishedSessions.Keys.First());
        }
    }
}
