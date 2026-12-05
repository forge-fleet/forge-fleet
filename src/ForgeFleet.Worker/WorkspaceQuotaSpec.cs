namespace ForgeFleet.Worker;

/// <summary>One attempt's <c>ResourceQuota</c>. Every value is operator policy.</summary>
public sealed record WorkspaceQuotaSpec
{
    public required string Name { get; init; }
    public required string RequestsCpu { get; init; }
    public required string RequestsMemory { get; init; }
    public required string LimitsCpu { get; init; }
    public required string LimitsMemory { get; init; }
    public required string Pods { get; init; }
    public required string PersistentVolumeClaims { get; init; }
    public required string RequestsStorage { get; init; }
}
