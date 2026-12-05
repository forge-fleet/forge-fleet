namespace ForgeFleet.Worker;

/// <summary>
/// The workspace PVC's fixed shape. Reclaim is a StorageClass property, so the expected policy travels with
/// the spec rather than being a field on the PVC that Kubernetes would ignore (SPEC §16.8).
/// </summary>
public sealed record WorkspacePvcSpec
{
    public required string Name { get; init; }
    public required string Size { get; init; }
    public required string StorageClass { get; init; }

    /// <summary>The reclaim policy the StorageClass must carry; asserted, never assumed by the PVC.</summary>
    public required string ReclaimPolicy { get; init; }

    /// <summary>One writer is all a single attempt needs, and it keeps the claim portable across plugins.</summary>
    public string AccessMode { get; init; } = "ReadWriteOnce";
}
