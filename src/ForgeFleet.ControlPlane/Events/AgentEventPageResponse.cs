namespace ForgeFleet.ControlPlane.Events;

/// <summary>
/// The body of a history page. <see cref="NextSequence"/> is the cursor to pass as <c>after</c> next,
/// and <see cref="HasMore"/> says whether another page follows. An empty <see cref="Events"/> with
/// <see cref="HasMore"/> false is a run that has nothing beyond the cursor, not an error.
/// <see cref="HistoryExpired"/> distinguishes that empty page from one whose history retention removed,
/// so a reader never mistakes an aged-out run for a run where nothing happened. SPEC §12.3, ADR-0042.
/// </summary>
public sealed record AgentEventPageResponse(
    long RunId,
    long NextSequence,
    bool HasMore,
    bool HistoryExpired,
    IReadOnlyList<AgentEventResponse> Events);
