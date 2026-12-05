namespace ForgeFleet.Worker;

/// <summary>Per-container <c>LimitRange</c> defaults for a workspace namespace. Operator policy only.</summary>
public sealed class WorkspaceLimitRangeOptions
{
    public string DefaultRequestCpu { get; set; } = "100m";
    public string DefaultRequestMemory { get; set; } = "128Mi";
    public string DefaultCpu { get; set; } = "1";
    public string DefaultMemory { get; set; } = "1Gi";
}
