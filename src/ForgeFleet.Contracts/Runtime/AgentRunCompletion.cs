namespace ForgeFleet.Contracts.Runtime;

/// <summary>
/// The adapter's terminal result for one run, already mapped to the platform's outcome vocabulary. It is the
/// Supervisor's claim, not a platform state change: the Control Plane decides whether a finish report applies.
/// SPEC §11.2, §11.4.
/// </summary>
/// <param name="Outcome">Either <c>Completed</c> or <c>Failed</c>, from the process result.</param>
/// <param name="Detail">A redacted explanation of the result.</param>
public sealed record AgentRunCompletion(Lifecycle.AgentRunOutcome Outcome, string? Detail = null);
