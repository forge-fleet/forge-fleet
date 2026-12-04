namespace ForgeFleet.ControlPlane.Events;

/// <summary>
/// The body of a history page. <see cref="NextSequence"/> is the cursor to pass as <c>after</c> next,
/// and <see cref="HasMore"/> says whether another page follows. An empty <see cref="Events"/> with
/// <see cref="HasMore"/> false is a run that has nothing beyond the cursor, not an error. SPEC §12.3.
/// </summary>
public sealed record AgentEventPageResponse(
    string RunId,
    long NextSequence,
    bool HasMore,
    IReadOnlyList<AgentEventResponse> Events);
