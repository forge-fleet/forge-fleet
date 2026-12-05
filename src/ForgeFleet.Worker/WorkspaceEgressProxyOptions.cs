namespace ForgeFleet.Worker;

/// <summary>
/// The enforcing egress proxy a workspace may reach. The namespace and port are configuration so the
/// rendered NetworkPolicy agrees with the chart that deploys the proxy (SPEC §17 SEC-03).
/// </summary>
public sealed class WorkspaceEgressProxyOptions
{
    public string Namespace { get; set; } = "platform";
    public int Port { get; set; } = 3128;
}
