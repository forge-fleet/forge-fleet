namespace ForgeFleet.ControlPlane.Authorization;

/// <summary>
/// Marks an endpoint whose capability is decided by the submitted command's type rather than by a
/// static policy. The marker is metadata so <see cref="CommandCapabilityMiddleware"/> matches an
/// endpoint instead of a path string. SPEC §9.1, ADR-0031.
/// </summary>
public sealed class RequireCommandCapabilityMetadata
{
    public static RequireCommandCapabilityMetadata Instance { get; } = new();
}
