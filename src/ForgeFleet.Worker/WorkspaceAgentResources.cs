namespace ForgeFleet.Worker;

/// <summary>
/// The agent container's resource shape, copied from the operator's quota so the Job can always be admitted. A constant in
/// the renderer would be a value the quota does not know about, and a Job asking for more than its namespace allows is
/// refused by admission rather than scheduled (SPEC §16.8).
/// </summary>
public sealed record WorkspaceAgentResources
{
    public required string RequestsCpu { get; init; }
    public required string RequestsMemory { get; init; }
    public required string LimitsCpu { get; init; }
    public required string LimitsMemory { get; init; }
}
