namespace ForgeFleet.Worker;

/// <summary>The per-attempt <c>ResourceQuota</c> a workspace namespace carries. Operator policy only.</summary>
public sealed class WorkspaceQuotaOptions
{
    public string RequestsCpu { get; set; } = "2";
    public string RequestsMemory { get; set; } = "4Gi";
    public string LimitsCpu { get; set; } = "4";
    public string LimitsMemory { get; set; } = "8Gi";
    public string Pods { get; set; } = "10";
    public string PersistentVolumeClaims { get; set; } = "1";
    public string RequestsStorage { get; set; } = "10Gi";
}
