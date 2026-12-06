namespace ForgeFleet.Contracts.Audit;

/// <summary>
/// What an audited decision was made about: a run, or the attempt behind it. A refusal may name only
/// one of them — an action aimed at another project's run records the target without revealing any of
/// the run's content — so both are optional and a row is valid with either or neither. SPEC §10, LC-08.
/// </summary>
public sealed record AuditTarget
{
    /// <summary>The run the decision concerned, when the action named one this platform mints. SPEC §10.</summary>
    public long? RunId { get; init; }

    /// <summary>
    /// The attempt the decision concerned. An external identity the LLM Gateway mints, so it stays text
    /// rather than being converted to a key this service does not own. SPEC §10.
    /// </summary>
    public string? AttemptId { get; init; }

    /// <summary>The decision concerned no run or attempt in particular.</summary>
    public static AuditTarget None { get; } = new();

    public static AuditTarget ForRun(long runId) => new() { RunId = runId };

    public static AuditTarget ForAttempt(string attemptId) => new() { AttemptId = attemptId };
}
