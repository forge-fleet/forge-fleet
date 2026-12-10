using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.ControlPlane.AgentRuns;

/// <summary>
/// The outcome of asking the store to create a run. A replay and a fresh insert are separate cases
/// because only one of them created a resource, and a caller that cannot tell them apart would send
/// a misleading <c>201</c> on every retry. SPEC §16.4.
/// </summary>
/// <remarks>
/// The store, not the endpoint, decides between these: only the store can see whether the attempt
/// already has a run, so the choice between "create", "replay", and "refuse the deadline" cannot be
/// split across a read and a write. That is also why an expiring deadline is judged here rather than
/// before the lookup — a rejected retry of an expired run would otherwise look like a fresh create.
/// </remarks>
public abstract record CreateRunResult
{
    private CreateRunResult()
    {
    }

    /// <summary>The run was persisted and one <c>RunStarted</c> event was written with it.</summary>
    public sealed record Created(AgentRun Run) : CreateRunResult;

    /// <summary>
    /// The same create arrived again. The original run is returned and nothing was written, so a
    /// retry cannot mint a second run for the attempt. SPEC §16.4.
    /// </summary>
    public sealed record Replayed(AgentRun Run) : CreateRunResult;

    /// <summary>The create conflicts with the run the attempt already has. Nothing was persisted.</summary>
    public sealed record Conflicted(CreateRunConflictReason Reason) : CreateRunResult;

    /// <summary>
    /// The task is unknown in the caller's project. Nothing was persisted. Reported as <c>404</c> so a
    /// task in another project is indistinguishable from one that does not exist. SPEC §12.3, ADR-0030.
    /// </summary>
    public sealed record TaskNotFound : CreateRunResult;

    /// <summary>
    /// The request is well formed but cannot be honoured as sent — today only a fresh run whose
    /// deadline is not in the future. Nothing was persisted. SPEC §3, §16.3.
    /// </summary>
    public sealed record Rejected(CreateRunRejectionReason Reason) : CreateRunResult;
}
