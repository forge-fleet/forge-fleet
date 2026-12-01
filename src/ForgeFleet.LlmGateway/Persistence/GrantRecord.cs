using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.Contracts.Llm;

namespace ForgeFleet.LlmGateway.Persistence;

/// <summary>
/// One issued grant and its running budget, as a database row. The row is the unit of atomicity:
/// every operation that changes <c>RequestsUsed</c> or the budget counters takes a row lock in the
/// same transaction that reads them. SPEC §15.2.
/// </summary>
/// <remarks>
/// In-flight requests are deliberately not stored here. A counter on this row can only be released
/// by the process that incremented it, so a crash leaks the slot; live requests are rows in
/// <see cref="GrantClaimRecord"/> with their own expiry instead. ADR-0012.
/// </remarks>
public sealed class GrantRecord
{
    public required string TokenHash { get; set; }

    public required string AttemptId { get; set; }

    /// <summary>Comma-separated allowlist. A join table would be more normalized; this list is tiny and never queried by model.</summary>
    public required string AllowedModels { get; set; }

    public required DateTimeOffset ExpiresAt { get; set; }

    public DateTimeOffset? RevokedAt { get; set; }

    public required int RequestLimit { get; set; }

    public required int MaxConcurrentRequests { get; set; }

    public int RequestsUsed { get; set; }

    public long InputLimit { get; set; }

    public long OutputLimit { get; set; }

    public long ReservedFinalizationInput { get; set; }

    public long ReservedFinalizationOutput { get; set; }

    public long ActualInputTokens { get; set; }

    public long ActualOutputTokens { get; set; }

    public int ActualRequests { get; set; }

    public long OutstandingInputReservations { get; set; }

    public long OutstandingOutputReservations { get; set; }

    public int OutstandingRequestReservations { get; set; }

    public long UnknownInputTokens { get; set; }

    public long UnknownOutputTokens { get; set; }

    public ModelAccessGrant ToGrant() => new()
    {
        AttemptId = AttemptId,
        TokenHash = TokenHash,
        AllowedModels = AllowedModels.Length == 0
            ? [with(StringComparer.Ordinal)]
            : AllowedModels.Split(',', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal),
        ExpiresAt = ExpiresAt,
        RequestLimit = RequestLimit,
        MaxConcurrentRequests = MaxConcurrentRequests,
        RevokedAt = RevokedAt,
    };

    public RunBudgetState ToBudget() => new()
    {
        InputLimit = InputLimit,
        OutputLimit = OutputLimit,
        RequestLimit = RequestLimit,
        ReservedFinalizationInput = ReservedFinalizationInput,
        ReservedFinalizationOutput = ReservedFinalizationOutput,
        ActualInputTokens = ActualInputTokens,
        ActualOutputTokens = ActualOutputTokens,
        ActualRequests = ActualRequests,
        OutstandingInputReservations = OutstandingInputReservations,
        OutstandingOutputReservations = OutstandingOutputReservations,
        OutstandingRequestReservations = OutstandingRequestReservations,
        UnknownInputTokens = UnknownInputTokens,
        UnknownOutputTokens = UnknownOutputTokens,
    };

    public void Apply(RunBudgetState budget)
    {
        InputLimit = budget.InputLimit;
        OutputLimit = budget.OutputLimit;
        RequestLimit = budget.RequestLimit;
        ReservedFinalizationInput = budget.ReservedFinalizationInput;
        ReservedFinalizationOutput = budget.ReservedFinalizationOutput;
        ActualInputTokens = budget.ActualInputTokens;
        ActualOutputTokens = budget.ActualOutputTokens;
        ActualRequests = budget.ActualRequests;
        OutstandingInputReservations = budget.OutstandingInputReservations;
        OutstandingOutputReservations = budget.OutstandingOutputReservations;
        OutstandingRequestReservations = budget.OutstandingRequestReservations;
        UnknownInputTokens = budget.UnknownInputTokens;
        UnknownOutputTokens = budget.UnknownOutputTokens;
    }

    public static GrantRecord Create(ModelAccessGrant grant, RunBudgetState budget)
    {
        var record = new GrantRecord
        {
            TokenHash = grant.TokenHash,
            AttemptId = grant.AttemptId,
            AllowedModels = string.Join(',', grant.AllowedModels.Order(StringComparer.Ordinal)),
            ExpiresAt = grant.ExpiresAt,
            RevokedAt = grant.RevokedAt,
            RequestLimit = grant.RequestLimit,
            MaxConcurrentRequests = grant.MaxConcurrentRequests,
        };

        record.Apply(budget);
        return record;
    }
}
