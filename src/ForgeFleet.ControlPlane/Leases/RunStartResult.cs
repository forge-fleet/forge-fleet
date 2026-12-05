using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.ControlPlane.Leases;

/// <summary>The outcome of reporting a run started. Refusals are explicit so a Supervisor learns it lost the run.</summary>
public abstract record RunStartResult
{
    private RunStartResult()
    {
    }

    /// <summary>The run is <c>Running</c> (now or already), so the report is satisfied. SPEC §11.2.</summary>
    public sealed record Recorded(AgentRunState State) : RunStartResult;

    /// <summary>The lease fence refused the call: wrong worker, stale epoch, or a lapsed lease. SPEC §11.3.</summary>
    public sealed record Refused(LeaseFence Fence) : RunStartResult;

    public sealed record RunNotFound : RunStartResult;

    /// <summary>The run is not in a state a start may come from — for example it was already terminated.</summary>
    public sealed record NotStartable(AgentRunState State) : RunStartResult;
}
