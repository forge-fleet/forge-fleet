namespace ForgeFleet.ControlPlane.Events;

/// <summary>
/// The read side of a run's durable event history. Kept as an interface so the endpoint is testable
/// against a substitute, while production reads PostgreSQL per request with no in-process buffer
/// (ADR-0011). SPEC §12.3, §16.11.
/// </summary>
public interface IAgentEventStore
{
    /// <summary>
    /// Reads one page of a run's events after <paramref name="afterSequence"/>, oldest first.
    /// </summary>
    /// <param name="projectId">
    /// The caller's project. A run in another project is reported as a miss, so the answer is the same
    /// <c>404</c> an unknown id gets. SPEC §12.3, ADR-0030.
    /// </param>
    /// <returns>
    /// The page, or <see langword="null"/> when no run with that id exists in the caller's project — the
    /// endpoint turns that into a <c>404</c>. An existing run with no events is an empty page, not a
    /// miss. SPEC §12.3.
    /// </returns>
    Task<AgentEventPage?> ReadAsync(
        long runId,
        long projectId,
        long afterSequence,
        int max,
        CancellationToken cancellationToken);
}
