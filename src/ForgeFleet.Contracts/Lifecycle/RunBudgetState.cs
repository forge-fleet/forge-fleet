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
    /// <param name="allowFinalizationReserve">
    /// Whether this reservation may use the budget held back for finalization. Only a finalization
    /// credential passes <see langword="true"/>; the agent's ordinary token must not, or it could
    /// spend the reserve it is meant to leave untouched. Both settings still respect the hard limits.
    /// SPEC §15.2.
    /// </param>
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
    /// Returns a held reservation to the budget without recording usage. Used when the claim that
    /// owns the reservation is presumed abandoned — a whole hold past its lease — because the request
    /// is then never going to complete, so the amount it held stops counting. Passing zeroes is a
    /// no-op, which is what keeps a settled claim from releasing a second time.
    /// SPEC §15.2, ADR-0015, ADR-0017.
    /// </summary>
    public RunBudgetState ReleaseReservation(long inputTokens, long outputTokens, int requests)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(inputTokens);
        ArgumentOutOfRangeException.ThrowIfNegative(outputTokens);
        ArgumentOutOfRangeException.ThrowIfNegative(requests);

        return this with
        {
            OutstandingInputReservations = OutstandingInputReservations - inputTokens,
            OutstandingOutputReservations = OutstandingOutputReservations - outputTokens,
            OutstandingRequestReservations = OutstandingRequestReservations - requests,
        };
    }

    /// <summary>
    /// Records one completed request and the usage it is charged. Null observations are charged at
    /// <paramref name="inputTokens"/> / <paramref name="outputTokens"/> and surfaced as unknown, so
    /// spend the provider did not report is never treated as free. SPEC §15.2, LLM-03.
    /// </summary>
    public RunBudgetState RecordUsage(
        long inputTokens,
        long outputTokens,
        bool inputUnknown,
        bool outputUnknown)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(inputTokens);
        ArgumentOutOfRangeException.ThrowIfNegative(outputTokens);

        return this with
        {
            ActualRequests = ActualRequests + 1,
            ActualInputTokens = ActualInputTokens + inputTokens,
            ActualOutputTokens = ActualOutputTokens + outputTokens,
            UnknownInputTokens = UnknownInputTokens + (inputUnknown ? inputTokens : 0),
            UnknownOutputTokens = UnknownOutputTokens + (outputUnknown ? outputTokens : 0),
        };
    }

    /// <summary>
    /// Spends a reservation the provider may already have billed for, instead of returning it as
    /// unused. A cancelled or failed call leaves the reservation as the only evidence of cost, so it
    /// is charged as actual usage rather than released. It is deliberately not charged as
    /// <em>unknown</em>: the worst case is known, whereas <see cref="UnknownInputTokens"/> means the
    /// provider said nothing. SPEC §15.2, LLM-03, LLM-04, ADR-0016.
    /// </summary>
    public RunBudgetState ChargeReserved(long inputTokens, long outputTokens, int requests) =>
        Settle(inputTokens, outputTokens, requests, inputTokens, outputTokens);

    /// <summary>
    /// Reconciles a reservation against observed usage. A null observation means the provider said
    /// nothing, so the reserved amount is charged and recorded as unknown rather than treated as
    /// free. Releasing and recording are separate pure steps so expiry, which releases without
    /// usage, shares the same arithmetic. SPEC §15.2, LLM-03, ADR-0015.
    /// </summary>
    public RunBudgetState Settle(
        long reservedInputTokens,
        long reservedOutputTokens,
        int reservedRequests,
        long? actualInputTokens,
        long? actualOutputTokens)
    {
        var input = actualInputTokens ?? reservedInputTokens;
        var output = actualOutputTokens ?? reservedOutputTokens;

        return ReleaseReservation(reservedInputTokens, reservedOutputTokens, reservedRequests)
            .RecordUsage(input, output, actualInputTokens is null, actualOutputTokens is null);
    }

    private static double PercentUsed(long committed, long limit) =>
        limit <= 0 ? 0 : committed * 100.0 / limit;
}
