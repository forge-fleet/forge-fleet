namespace ForgeFleet.Worker;

/// <summary>Cluster DNS a workspace may reach, so names resolve and nothing else is allowed egress (SPEC §17 SEC-03).</summary>
public sealed class WorkspaceDnsOptions
{
    public string Namespace { get; set; } = "kube-system";
    public int Port { get; set; } = 53;
}
