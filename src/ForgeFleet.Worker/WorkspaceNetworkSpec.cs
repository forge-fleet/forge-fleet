namespace ForgeFleet.Worker;

/// <summary>The namespace's network posture: default-deny on both directions plus the allowed peers.</summary>
public sealed record WorkspaceNetworkSpec
{
    /// <summary>Both directions, always. A policy that lists neither allows every peer (SPEC §17 SEC-03).</summary>
    public required IReadOnlyList<string> PolicyTypes { get; init; }

    public required string DefaultDenyPolicyName { get; init; }
    public required string AllowPolicyName { get; init; }
    public required IReadOnlyList<WorkspacePeerSpec> AllowedPeers { get; init; }
}
