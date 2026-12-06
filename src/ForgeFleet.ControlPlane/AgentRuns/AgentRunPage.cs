namespace ForgeFleet.ControlPlane.AgentRuns;

/// <summary>
/// One page of a project's runs, newest first. <see cref="NextRunId"/> is the cursor to send as
/// <c>after</c> next, and <see cref="HasMore"/> says whether another page follows. The store returns
/// domain summaries, never the table row, so the endpoint depends on the projection rather than the
/// schema. SPEC §12.3, ADR-0032.
/// </summary>
/// <param name="Runs">The summaries on this page, ordered by descending run id.</param>
/// <param name="NextRunId">
/// The cursor to pass as <c>after</c> next: the smallest run id on this page, or the request's cursor
/// unchanged when the page was empty.
/// </param>
/// <param name="HasMore">Whether older runs remain beyond this page.</param>
public sealed record AgentRunPage(
    IReadOnlyList<AgentRunSummary> Runs,
    long? NextRunId,
    bool HasMore);
