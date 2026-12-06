namespace ForgeFleet.ControlPlane.AgentRuns;

/// <summary>
/// The body of a run-list page. <see cref="NextRunId"/> is the cursor to pass as <c>after</c> next, and
/// <see cref="HasMore"/> says whether another page follows. An empty <see cref="Runs"/> with
/// <see cref="HasMore"/> false is a project with nothing beyond the cursor, not an error. SPEC §12.3.
/// </summary>
public sealed record AgentRunPageResponse(
    long? NextRunId,
    bool HasMore,
    IReadOnlyList<AgentRunSummary> Runs);
