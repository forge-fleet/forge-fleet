namespace ForgeFleet.Contracts.Lifecycle;

/// <summary>
/// How close committed spend is to a limit. Thresholds are evaluated on committed
/// (actual + outstanding) usage so an in-flight request cannot push the run past a
/// limit unnoticed. SPEC §16.5, §16.9.
/// </summary>
public enum BudgetThreshold
{
    Normal,
    Warning,
    Finalization,
    HardLimit,
}
