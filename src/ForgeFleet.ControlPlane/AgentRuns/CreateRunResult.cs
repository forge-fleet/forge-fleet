using ForgeFleet.ControlPlane.Persistence;

namespace ForgeFleet.ControlPlane.AgentRuns;

/// <summary>
/// The outcome of asking the store to create a run. A replay and a fresh insert are separate cases
/// because only one of them created a resource, and a caller that cannot tell them apart would send
/// a misleading <c>201</c> on every retry. SPEC §16.4.
/// </summary>
public abstract record CreateRunResult
{
    private CreateRunResult()
    {
    }

    /// <summary>The run was persisted and one <c>RunStarted</c> event was written with it.</summary>
    public sealed record Created(AgentRunRecord Run) : CreateRunResult;

    /// <summary>
    /// The same create arrived again. The original run is returned and nothing was written, so a
    /// retry cannot mint a second run for the attempt. SPEC §16.4.
    /// </summary>
    public sealed record Replayed(AgentRunRecord Run) : CreateRunResult;

    /// <summary>The create could not be honoured as asked; nothing was persisted.</summary>
    public sealed record Conflicted(CreateRunConflictReason Reason) : CreateRunResult;
}
