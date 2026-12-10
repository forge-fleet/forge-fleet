using ForgeFleet.Contracts.Events;

namespace ForgeFleet.ControlPlane.Events;

/// <summary>
/// One page of a run's event history, in per-run sequence order. <see cref="NextSequence"/> is the
/// cursor to send next, and <see cref="HasMore"/> says whether another page follows without waiting.
/// SPEC §12.3.
/// </summary>
/// <param name="Events">The events after the requested cursor, up to the page bound.</param>
/// <param name="NextSequence">
/// The cursor to pass as <c>after</c> next: the highest sequence on this page, or the request's
/// cursor unchanged when the page was empty.
/// </param>
/// <param name="HasMore">Whether more events remain beyond this page.</param>
/// <param name="HistoryExpired">
/// Whether retention has deleted any event from this run. An empty page with this set is an expired
/// history, not a run that never did anything. SPEC §12.3, ADR-0042.
/// </param>
public sealed record AgentEventPage(
    IReadOnlyList<AgentEvent> Events,
    long NextSequence,
    bool HasMore,
    bool HistoryExpired);
