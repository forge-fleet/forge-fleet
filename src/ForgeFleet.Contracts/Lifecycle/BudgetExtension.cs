namespace ForgeFleet.Contracts.Lifecycle;

public sealed record BudgetExtension(
    long InputTokenLimit,
    long OutputTokenLimit,
    int RequestLimit,
    int MaxConcurrentRequests);
