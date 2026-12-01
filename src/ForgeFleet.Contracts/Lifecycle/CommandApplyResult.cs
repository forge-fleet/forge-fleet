namespace ForgeFleet.Contracts.Lifecycle;

/// <summary>
/// What happened when a command was applied to a run. The three cases are deliberately
/// distinct: a caller may retry a conflict after re-reading the run, but a rejection is a
/// decision about the command itself and retrying it changes nothing. SPEC §12.3, §16.3.
/// </summary>
public abstract record CommandApplyResult
{
    private CommandApplyResult()
    {
    }

    /// <summary>
    /// The command was applied. <see cref="NewState"/> is the run's state afterwards, which
    /// is the previous state for commands that change instructions rather than lifecycle.
    /// </summary>
    public sealed record Applied(AgentRunState NewState) : CommandApplyResult;

    /// <summary>The command was refused before it changed anything. SPEC §9.1, §16.3.</summary>
    public sealed record Rejected(CommandRejectionReason Reason) : CommandApplyResult;

    /// <summary>
    /// The command could not be applied to the run as it stood. Nothing changed; the caller
    /// re-reads the run and decides whether to retry. SPEC §11.2, §12.3.
    /// </summary>
    public sealed record Conflict(CommandConflictReason Reason) : CommandApplyResult;
}
