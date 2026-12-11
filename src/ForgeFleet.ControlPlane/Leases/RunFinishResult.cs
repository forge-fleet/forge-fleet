using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.ControlPlane.Leases;

/// <summary>
/// The outcome of reporting a run finished. Refusals are explicit so a Supervisor learns it lost the run and a
/// run the platform already ended cannot have its state or outcome rewritten. SPEC §11.2, §11.3, §11.4.
/// </summary>
public abstract record RunFinishResult
{
    private RunFinishResult()
    {
    }

    /// <summary>The run is <c>Finished</c> with the reported outcome, now or from an earlier identical report.</summary>
    public sealed record Recorded(AgentRunState State, AgentRunOutcome Outcome) : RunFinishResult;

    /// <summary>The lease fence refused the call: wrong worker, stale epoch, or a lapsed lease. SPEC §11.3.</summary>
    public sealed record Refused(LeaseFence Fence) : RunFinishResult;

    public sealed record RunNotFound : RunFinishResult;

    /// <summary>
    /// The transition was refused because the attempt's credential could not be withdrawn. The transaction rolled
    /// back, so the run keeps the state it had and the report can be retried. SPEC §15.2, ADR-0026.
    /// </summary>
    public sealed record CredentialOperationFailed(string Detail) : RunFinishResult;

    /// <summary>
    /// The run is in a state from which a finish report may not apply — the platform already decided it, or it
    /// has not begun work. The state is returned so the caller can tell an early report from a late one.
    /// SPEC §11.2, §11.4.
    /// </summary>
    public sealed record NotFinishable(AgentRunState State) : RunFinishResult;
}
