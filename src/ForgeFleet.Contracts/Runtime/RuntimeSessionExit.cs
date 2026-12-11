namespace ForgeFleet.Contracts.Runtime;

/// <summary>
/// How an adapter's session ended. The exit code is the adapter's process result when it has one; a transport that
/// cannot observe one — a bridge that only sees a closed stream — reports <see langword="null"/> rather than
/// inventing success. The Supervisor maps a zero exit to <c>Completed</c> and anything else to <c>Failed</c>.
/// SPEC §11.2, §11.4.
/// </summary>
/// <param name="ExitCode">The process exit code, or <see langword="null"/> when it cannot be observed.</param>
/// <param name="Detail">A redacted explanation, never a credential or a raw agent output.</param>
public sealed record RuntimeSessionExit(int? ExitCode, string? Detail = null);

/// <summary>
/// The adapter's terminal result for one run, already mapped to the platform's outcome vocabulary. It is the
/// Supervisor's claim, not a platform state change: the Control Plane decides whether a finish report applies.
/// SPEC §11.2, §11.4.
/// </summary>
/// <param name="Outcome">Either <c>Completed</c> or <c>Failed</c>, from the process result.</param>
/// <param name="Detail">A redacted explanation of the result.</param>
public sealed record AgentRunCompletion(Lifecycle.AgentRunOutcome Outcome, string? Detail = null);
