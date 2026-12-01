namespace ForgeFleet.Contracts.Lifecycle;

/// <summary>
/// An immutable snapshot of one run's budget: its limits and its counters. Every transition
/// returns a new snapshot, so the rules can be applied by a store that owns the row rather than by
/// an object that owns the state. That is what lets the same arithmetic run behind a database row
/// lock and inside a single process without two implementations drifting apart.
/// SPEC §10, §15.2.
/// </summary>
public sealed record RunBudgetState
{
    public long InputLimit { get; init; } = long.MaxValue;
    public long OutputLimit { get; init; } = long.MaxValue;
    public int RequestLimit { get; init; } = int.MaxValue;

    /// <summary>Set aside for finalization; ordinary requests must not consume it. SPEC §15.2.</summary>
    public long ReservedFinalizationInput { get; init; }
    public long ReservedFinalizationOutput { get; init; }

    public int WarningPercent { get; init; } = 85;
    public int FinalizationPercent { get; init; } = 95;
    public int HardLimitPercent { get; init; } = 100;

    public long ActualInputTokens { get; init; }
    public long ActualOutputTokens { get; init; }
    public int ActualRequests { get; init; }

    public long OutstandingInputReservations { get; init; }
    public long OutstandingOutputReservations { get; init; }
    public int OutstandingRequestReservations { get; init; }

    /// <summary>
    /// Usage that could not be reconciled. Never discarded; surfaced as unknown spend
    /// so no precise cap is claimed on it. SPEC §15.1 LLM-03.
    /// </summary>
    public long UnknownInputTokens { get; init; }
    public long UnknownOutputTokens { get; init; }

    public bool HasUnknownUsage => UnknownInputTokens > 0 || UnknownOutputTokens > 0;

    /// <summary>
    /// Conservative: an outstanding reservation counts as spent until reconciled.
    /// SPEC §15.2.
    /// </summary>
    public long CommittedInputTokens => ActualInputTokens + OutstandingInputReservations;

    public long CommittedOutputTokens => ActualOutputTokens + OutstandingOutputReservations;

    public int CommittedRequests => ActualRequests + OutstandingRequestReservations;

    public BudgetThreshold Threshold
    {
        get
        {
            var worst = Math.Max(
                PercentUsed(CommittedInputTokens, InputLimit),
                Math.Max(
                    PercentUsed(CommittedOutputTokens, OutputLimit),
                    PercentUsed(CommittedRequests, RequestLimit)));

            // Each hard limit applies independently; the earliest condition wins.
            // SPEC §16.9.
            if (worst >= HardLimitPercent)
            {
                return BudgetThreshold.HardLimit;
            }

            if (worst >= FinalizationPercent)
            {
                return BudgetThreshold.Finalization;
            }

            return worst >= WarningPercent ? BudgetThreshold.Warning : BudgetThreshold.Normal;
        }
    }

    /// <summary>
    /// The outcome of asking to reserve. On refusal <see cref="Next"/> is this same snapshot, so a
    /// caller that persists unconditionally cannot accidentally record a reservation. SPEC §15.2.
    /// </summary>
    public BudgetDecision TryReserve(
        long inputTokens,
        long outputTokens,
        bool allowFinalizationReserve = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(inputTokens);
        ArgumentOutOfRangeException.ThrowIfNegative(outputTokens);

        var usableInput = InputLimit - (allowFinalizationReserve ? 0 : ReservedFinalizationInput);
        var usableOutput = OutputLimit - (allowFinalizationReserve ? 0 : ReservedFinalizationOutput);

        if (CommittedInputTokens + inputTokens > usableInput
            || CommittedOutputTokens + outputTokens > usableOutput
            || CommittedRequests + 1 > RequestLimit)
        {
            return new BudgetDecision(false, this);
        }

        return new BudgetDecision(true, this with
        {
            OutstandingInputReservations = OutstandingInputReservations + inputTokens,
            OutstandingOutputReservations = OutstandingOutputReservations + outputTokens,
            OutstandingRequestReservations = OutstandingRequestReservations + 1,
        });
    }

    /// <summary>
    /// Reconciles a reservation against observed usage. A null observation means the provider said
    /// nothing, so the reserved amount is charged and recorded as unknown rather than treated as
    /// free. SPEC §15.2, LLM-03.
    /// </summary>
    public RunBudgetState Settle(
        long reservedInputTokens,
        long reservedOutputTokens,
        long? actualInputTokens,
        long? actualOutputTokens)
    {
        var input = actualInputTokens ?? reservedInputTokens;
        var output = actualOutputTokens ?? reservedOutputTokens;

        return this with
        {
            OutstandingInputReservations = OutstandingInputReservations - reservedInputTokens,
            OutstandingOutputReservations = OutstandingOutputReservations - reservedOutputTokens,
            OutstandingRequestReservations = OutstandingRequestReservations - 1,
            ActualRequests = ActualRequests + 1,
            ActualInputTokens = ActualInputTokens + input,
            ActualOutputTokens = ActualOutputTokens + output,
            UnknownInputTokens = UnknownInputTokens + (actualInputTokens is null ? input : 0),
            UnknownOutputTokens = UnknownOutputTokens + (actualOutputTokens is null ? output : 0),
        };
    }

    private static double PercentUsed(long committed, long limit) =>
        limit <= 0 ? 0 : committed * 100.0 / limit;
}
