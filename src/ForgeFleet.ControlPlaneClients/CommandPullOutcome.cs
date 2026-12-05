namespace ForgeFleet.ControlPlaneClients;

/// <summary>
/// What one command pull produced. <see cref="Fenced"/> is separate from <see cref="Unavailable"/>
/// because a refused pull means this worker no longer owns the run and must drop it, while a failed one
/// only means the answer is unknown. SPEC §11.3, §19 LC-09.
/// </summary>
public abstract record CommandPullOutcome
{
    private CommandPullOutcome()
    {
    }

    public sealed record Pulled(CommandBatch Batch) : CommandPullOutcome;

    /// <summary>The Control Plane refused the lease: a later holder superseded this worker, or it lapsed.</summary>
    public sealed record Fenced : CommandPullOutcome;

    /// <summary>The Control Plane could not be reached or answered unexpectedly; the hold is unconfirmed.</summary>
    public sealed record Unavailable : CommandPullOutcome;
}
