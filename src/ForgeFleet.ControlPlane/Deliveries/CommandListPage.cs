namespace ForgeFleet.ControlPlane.Deliveries;

/// <summary>
/// One page of a run's commands in per-run sequence order. <see cref="NextSequence"/> is the cursor to
/// send as <c>after</c> next, and <see cref="HasMore"/> says whether another page follows. The store
/// returns domain summaries, never the table row, so the endpoint depends on the projection rather than
/// the schema. SPEC §12.3, ADR-0032, ADR-0036.
/// </summary>
/// <param name="Commands">The summaries on this page, ordered by ascending sequence.</param>
/// <param name="NextSequence">
/// The cursor to pass as <c>after</c> next: the highest sequence on this page, or the request's cursor
/// unchanged when the page was empty.
/// </param>
/// <param name="HasMore">Whether more commands remain beyond this page.</param>
public sealed record CommandListPage(
    IReadOnlyList<CommandSummary> Commands,
    long NextSequence,
    bool HasMore);
