namespace ForgeFleet.Worker;

/// <summary>
/// One allowed egress peer, selected by the namespace label every namespace carries, plus the ports it accepts.
/// There is no CIDR peer here on purpose: a workspace reaches the proxy, the LLM Gateway, and DNS, never the
/// internet directly (SPEC §17 SEC-03).
/// </summary>
public sealed record WorkspacePeerSpec
{
    public required string Namespace { get; init; }

    /// <summary>
    /// The ports the peer is reachable on, each with its protocol. A peer can answer on more than one protocol
    /// at the same port — DNS answers UDP 53 and TCP 53, and resolvers query UDP first — so a single port with a
    /// single protocol would drop the common case while looking reachable (SPEC §17 SEC-03).
    /// </summary>
    public required IReadOnlyList<WorkspacePeerPort> Ports { get; init; }
}

/// <summary>One transport and port a peer is reachable on, as a NetworkPolicy port entry.</summary>
public sealed record WorkspacePeerPort(string Protocol, int Port);
