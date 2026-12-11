namespace ForgeFleet.Contracts.Runtime;

/// <summary>
/// The runtime side of one leased run: start the session, apply a command to it, and stop it. It is the seam
/// between the loop that holds the lease and the adapter that is a coding engine, so the transport from the
/// Controller to the Supervisor (still open in SPEC §25) can change without touching the lease logic, and the
/// loop's reports are driven by the adapter's answers rather than by a constant. SPEC §16.4, §16.7.
/// </summary>
public interface IAgentRunHost
{
    /// <summary>
    /// Starts the runtime for a freshly claimed run. <see cref="RunStartReport.Started"/> is the adapter's
    /// confirmation that the session exists; a caller must not report <c>Running</c> without it.
    /// </summary>
    Task<RunStartReport> StartAsync(AgentRunAssignment assignment, CancellationToken cancellationToken);

    /// <summary>
    /// Hands one command to the runtime. Returns <see cref="CommandApplicationOutcome.Applied"/> only when the
    /// adapter confirmed applying the instruction, never a silent success. SPEC §12.3, §16.3.
    /// </summary>
    Task<CommandApplication> DispatchAsync(long runId, RuntimeCommand command, CancellationToken cancellationToken);

    /// <summary>
    /// The adapter's terminal result for a run this host started, or <see langword="null"/> when no session exists
    /// for it. The task completes when the adapter's session ends; its outcome is already mapped to
    /// <c>Completed</c>/<c>Failed</c>, so the lease loop only has to report it. SPEC §11.2, §11.4, §16.7.
    /// </summary>
    Task<AgentRunCompletion>? CompletionFor(long runId);

    /// <summary>Stops the session for a run this host started, so a run that will not be reported leaves no work behind.</summary>
    Task StopAsync(long runId, CancellationToken cancellationToken);
}
