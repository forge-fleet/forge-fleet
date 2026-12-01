namespace ForgeFleet.Contracts.Lifecycle;

/// <summary>
/// Why the run ended. Stored independently of <see cref="AgentRunState"/>. SPEC §11.2.
/// </summary>
public enum AgentRunOutcome
{
    Completed,
    BudgetExceeded,
    Cancelled,
    Killed,
    Failed,
    Lost,
}
