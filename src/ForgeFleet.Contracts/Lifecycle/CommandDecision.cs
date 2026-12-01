namespace ForgeFleet.Contracts.Lifecycle;

/// <summary>
/// A command the run has already reached a decision on. Supplied by the caller on a redelivery
/// so the applier can replay the original answer instead of applying the command twice.
/// Persisted as the AgentCommand row, not held inside <see cref="AgentRun"/>. SPEC §10, §16.4.
/// </summary>
/// <param name="Command">The command as it was first decided.</param>
/// <param name="Result">The decision reached for it.</param>
public sealed record CommandDecision(AgentCommand Command, CommandApplyResult Result);
