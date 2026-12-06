namespace ForgeFleet.Contracts.Events;

/// <summary>
/// Stable event names emitted by the platform. Clients and tests match on these strings,
/// so they are treated as a contract and changed deliberately. SPEC §16.11.
/// </summary>
/// <remarks>
/// The set lives in code, not a lookup table, so a name outside it is a compile error rather than a row
/// somebody inserted, and a consumer can switch exhaustively on the value the API returns. A database
/// of names would also make SPEC §27 impossible to verify from the tree. ADR-0023, AGENTS.md
/// "Working with the database".
/// </remarks>
public static class AgentEventNames
{
    public const string RunStarted = nameof(RunStarted);
    public const string RunLeased = nameof(RunLeased);
    public const string CommandAccepted = nameof(CommandAccepted);
    public const string CommandDelivered = nameof(CommandDelivered);
    public const string CommandApplied = nameof(CommandApplied);
    public const string CommandFailed = nameof(CommandFailed);
    public const string BudgetWarning = nameof(BudgetWarning);
    public const string BudgetFinalizationStarted = nameof(BudgetFinalizationStarted);
    public const string BudgetHardLimitReached = nameof(BudgetHardLimitReached);
    public const string CredentialRevoked = nameof(CredentialRevoked);
    public const string CheckpointStarted = nameof(CheckpointStarted);
    public const string CheckpointSaved = nameof(CheckpointSaved);
    public const string CheckpointFailed = nameof(CheckpointFailed);
    public const string AgentTerminated = nameof(AgentTerminated);
    public const string RunFinished = nameof(RunFinished);
    public const string CleanupCompleted = nameof(CleanupCompleted);
}
