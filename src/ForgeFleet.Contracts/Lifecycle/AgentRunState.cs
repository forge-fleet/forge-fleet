namespace ForgeFleet.Contracts.Lifecycle;

/// <summary>
/// State of an agent run. SPEC §11.2.
/// Terminal outcome and cleanup status are separate fields by design: a run can
/// have finished while its namespace deletion still needs retries.
/// </summary>
public enum AgentRunState
{
    Pending,
    Starting,
    Running,
    Pausing,
    Paused,
    Finalizing,
    Terminating,
    Checkpointing,
    Finished,
}
