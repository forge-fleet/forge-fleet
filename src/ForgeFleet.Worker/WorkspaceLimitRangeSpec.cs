namespace ForgeFleet.Worker;

/// <summary>Per-container <c>LimitRange</c> defaults, so a container that forgets a limit still gets one.</summary>
public sealed record WorkspaceLimitRangeSpec
{
    public required string Name { get; init; }
    public required string DefaultRequestCpu { get; init; }
    public required string DefaultRequestMemory { get; init; }
    public required string DefaultCpu { get; init; }
    public required string DefaultMemory { get; init; }
}
