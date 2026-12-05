namespace ForgeFleet.Contracts.Runtime;

using ForgeFleet.Contracts.Lifecycle;

/// <summary>
/// One command as a runtime adapter needs it, independent of the Control Plane's storage. It carries the
/// mode explicitly so an adapter refuses an unsupported one instead of substituting a neighbour.
/// SPEC §16.3, §16.4.
/// </summary>
public sealed record RuntimeCommand
{
    public required string CommandId { get; init; }
    public required string RunId { get; init; }
    public required AgentCommandType Type { get; init; }
    public required DeliveryMode Mode { get; init; }
    public string? Message { get; init; }
    public TimeSpan? GracePeriod { get; init; }
    public IReadOnlyList<FinalizationAction> FinalizationActions { get; init; } = [];
}
