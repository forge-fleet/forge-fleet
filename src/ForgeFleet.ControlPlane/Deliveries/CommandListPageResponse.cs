namespace ForgeFleet.ControlPlane.Deliveries;

/// <summary>
/// The body of a command-list page. <see cref="NextSequence"/> is the cursor to pass as <c>after</c>
/// next, and <see cref="HasMore"/> says whether another page follows. An empty
/// <see cref="Commands"/> with <see cref="HasMore"/> false is a run with no command beyond the cursor,
/// not an error. SPEC §12.3.
/// </summary>
public sealed record CommandListPageResponse(
    long RunId,
    long NextSequence,
    bool HasMore,
    IReadOnlyList<CommandSummaryResponse> Commands);
