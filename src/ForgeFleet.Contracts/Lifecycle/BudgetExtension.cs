namespace ForgeFleet.Contracts.Lifecycle;

/// <summary>A validated request to raise an attempt's Gateway limits. SPEC §16.2, §16.9.</summary>
public sealed record BudgetExtension(
    long InputTokenLimit,
    long OutputTokenLimit,
    int RequestLimit,
    int MaxConcurrentRequests);
