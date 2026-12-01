namespace ForgeFleet.Contracts.Lifecycle;

/// <summary>
/// The kinds of control instruction a run accepts. Acceptance per command type is
/// decided by <see cref="AgentCommand.IsAcceptableIn"/>. SPEC §9.1, §12.3.
/// </summary>
public enum AgentCommandType
{
    Steer,
    Pause,
    Resume,
    Checkpoint,
    RequestStatus,
    ExtendBudget,
    Finalize,
    Cancel,
    Kill,
}
