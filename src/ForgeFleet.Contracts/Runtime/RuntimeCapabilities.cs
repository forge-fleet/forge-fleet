namespace ForgeFleet.Contracts.Runtime;

/// <summary>
/// What a runtime adapter can actually do. Advertised, never assumed: an unsupported
/// mode produces an explicit capability error rather than a silent substitution.
/// SPEC §16.3, §16.7.
/// </summary>
public sealed record RuntimeCapabilities
{
    public bool SupportsImmediateSteering { get; init; }
    public bool SupportsQueueing { get; init; }
    public bool SupportsAbortTurn { get; init; }
    public bool SupportsSessionResume { get; init; }
    public bool SupportsSafePause { get; init; }
    public bool SupportsStructuredEvents { get; init; }

    /// <summary>Whether per-request token usage is reported; without it, spend is estimated. SPEC §15.1.</summary>
    public bool ReportsTokenUsage { get; init; }

    public static RuntimeCapabilities None { get; } = new();

    public bool Supports(Lifecycle.DeliveryMode mode) => mode switch
    {
        Lifecycle.DeliveryMode.Immediate => SupportsImmediateSteering,
        Lifecycle.DeliveryMode.Enqueue => SupportsQueueing,
        _ => SupportsSessionResume,
    };
}
