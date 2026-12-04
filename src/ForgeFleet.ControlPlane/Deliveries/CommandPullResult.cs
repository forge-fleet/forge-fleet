using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.ControlPlane.Deliveries;

/// <summary>
/// The outcome of a pull. <see cref="Refused"/> carries the fence that rejected it, so a partitioned
/// worker learns it was superseded instead of receiving another worker's commands. SPEC §11.3.
/// </summary>
public abstract record CommandPullResult
{
    private CommandPullResult()
    {
    }

    public sealed record Pulled(CommandBatch Batch) : CommandPullResult;

    public sealed record Refused(LeaseFence Fence) : CommandPullResult;
}
