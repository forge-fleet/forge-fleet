namespace ForgeFleet.LlmGateway;

/// <summary>
/// The limits a budget extension actually enforced after clamping to Gateway policy. The caller
/// records these, not the requested numbers, so run metadata cannot advertise a ceiling the ledger does
/// not hold. SPEC §15.2.
/// </summary>
public sealed record BudgetExtensionResult(
    long InputTokenLimit,
    long OutputTokenLimit,
    int RequestLimit,
    int MaxConcurrentRequests);
