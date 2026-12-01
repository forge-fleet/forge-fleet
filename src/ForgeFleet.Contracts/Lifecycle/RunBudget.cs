namespace ForgeFleet.Contracts.Lifecycle;

/// <summary>
/// Token and request accounting for one run. Reservation happens before forwarding,
/// actual usage is reconciled against it afterwards, and the finalization reserve is
/// unreachable by ordinary requests. SPEC §10, §15.2, §16.5.
/// </summary>
public sealed class RunBudget
{
    /// <summary>
    /// A fresh unbounded budget. Deliberately not a shared singleton: budgets are mutable
    /// accounting state, and two runs must never share one.
    /// </summary>
    public static RunBudget Unlimited => new();

    public long InputLimit { get; init; } = long.MaxValue;
    public long OutputLimit { get; init; } = long.MaxValue;
    public int RequestLimit { get; init; } = int.MaxValue;

    /// <summary>Set aside for finalization; ordinary requests must not consume it. SPEC §15.2.</summary>
    public long ReservedFinalizationInput { get; init; }
    public long ReservedFinalizationOutput { get; init; }

    public int WarningPercent { get; init; } = 85;
    public int FinalizationPercent { get; init; } = 95;
    public int HardLimitPercent { get; init; } = 100;

    public long ActualInputTokens { get; private set; }
    public long ActualOutputTokens { get; private set; }
    public int ActualRequests { get; private set; }

    public long OutstandingInputReservations { get; private set; }
    public long OutstandingOutputReservations { get; private set; }
    public int OutstandingRequestReservations { get; private set; }

    /// <summary>
    /// Usage that could not be reconciled. Never discarded; surfaced as unknown spend
    /// so no precise cap is claimed on it. SPEC §15.1 LLM-03.
    /// </summary>
    public long UnknownInputTokens { get; private set; }
    public long UnknownOutputTokens { get; private set; }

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

    private static double PercentUsed(long committed, long limit) =>
        limit <= 0 ? 0 : committed * 100.0 / limit;

    /// <summary>
    /// Reserves budget before a request is forwarded. Returns null when the request
    /// would exceed a limit, or would dip into the finalization reserve while the run
    /// is still doing ordinary work. SPEC §15.2.
    /// </summary>
    public BudgetReservation? TryReserve(long inputTokens, long outputTokens, bool allowFinalizationReserve = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(inputTokens);
        ArgumentOutOfRangeException.ThrowIfNegative(outputTokens);

        var usableInput = InputLimit - (allowFinalizationReserve ? 0 : ReservedFinalizationInput);
        var usableOutput = OutputLimit - (allowFinalizationReserve ? 0 : ReservedFinalizationOutput);

        if (CommittedInputTokens + inputTokens > usableInput
            || CommittedOutputTokens + outputTokens > usableOutput
            || CommittedRequests + 1 > RequestLimit)
        {
            return null;
        }

        OutstandingInputReservations += inputTokens;
        OutstandingOutputReservations += outputTokens;
        OutstandingRequestReservations++;

        return new BudgetReservation(this, inputTokens, outputTokens);
    }

    /// <summary>
    /// Reconciles a reservation with observed usage. Unknown usage is held at the
    /// reserved amount and recorded separately so it is never silently treated as free.
    /// SPEC §15.2, LLM-03.
    /// </summary>
    internal void Settle(BudgetReservation reservation, long? actualInput, long? actualOutput)
    {
        OutstandingInputReservations -= reservation.InputTokens;
        OutstandingOutputReservations -= reservation.OutputTokens;
        OutstandingRequestReservations--;
        ActualRequests++;

        var input = actualInput ?? reservation.InputTokens;
        var output = actualOutput ?? reservation.OutputTokens;

        ActualInputTokens += input;
        ActualOutputTokens += output;

        if (actualInput is null)
        {
            UnknownInputTokens += input;
        }

        if (actualOutput is null)
        {
            UnknownOutputTokens += output;
        }
    }
}
