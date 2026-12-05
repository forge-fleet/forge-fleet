namespace ForgeFleet.Worker;

/// <summary>
/// One allowed egress peer, selected by the namespace label every namespace carries, plus the one port it
/// accepts. There is no CIDR peer here on purpose: a workspace reaches the proxy and DNS, never the internet
/// directly (SPEC §17 SEC-03).
/// </summary>
public sealed record WorkspacePeerSpec
{
    public required string Namespace { get; init; }
    public required int Port { get; init; }
}
