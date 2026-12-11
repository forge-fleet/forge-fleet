namespace ForgeFleet.Worker;

/// <summary>
/// The agent container's resource shape, copied from the namespace's <see cref="WorkspaceLimitRangeOptions"/> — the
/// per-container defaults the LimitRange applies to a container that declares none. A constant in the renderer would be a
/// value the operator cannot see or change; a copy of the quota *totals* would let one agent consume the whole namespace
/// budget. The workspace's startup validation checks that these defaults fit inside the quota (SPEC §16.8).
/// </summary>
public sealed record WorkspaceAgentResources
{
    public required string RequestsCpu { get; init; }
    public required string RequestsMemory { get; init; }
    public required string LimitsCpu { get; init; }
    public required string LimitsMemory { get; init; }
}
