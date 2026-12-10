namespace ForgeFleet.Contracts.Runtime;

/// <summary>
/// The task handed to a runtime adapter. Carries the current requirements revision and, when the platform issued one,
/// the attempt-scoped credential — never the upstream model key. SPEC §16.1, LLM-01.
/// </summary>
public sealed record AgentTask
{
    public required long RunId { get; init; }
    public required long TaskId { get; init; }
    public required string AttemptId { get; init; }
    public required long RequirementsRevision { get; init; }

    /// <summary>
    /// Where the agent works. It is the run's snapshot, not the task's current revision, so a later task
    /// change never redirects work that was already accepted. SPEC §10, §11.1, §12.1.
    /// </summary>
    public required string RepositoryUrl { get; init; }

    public required string Branch { get; init; }

    /// <summary>
    /// The instruction snapshot the run was created from, passed through verbatim as untrusted text. It is
    /// required because a run is always bound to a task revision; the Supervisor must never invent one
    /// (SPEC §11.4, §16.1).
    /// </summary>
    public required string Instruction { get; init; }

    /// <summary>
    /// The opaque attempt-scoped token the adapter presents to the Gateway. It is not the provider key: a Supervisor
    /// that forwarded the key would break LLM-01, so this field carries only what the platform minted for the attempt.
    /// </summary>
    public string? AttemptToken { get; init; }

    /// <summary>
    /// The attempt-scoped key that authenticates the adapter to the Pi extension's loopback steering channel. It is
    /// minted with <see cref="AttemptToken"/> and is never the provider key. The adapter writes the raw value only to
    /// the session's <c>0600</c> credential directory and sends it to the extension; it is not logged or relayed.
    /// SPEC §16.3, §16.7.
    /// </summary>
    public string? SteerKey { get; init; }

    /// <summary>
    /// The working directory the adapter must use for this run. It is optional because no run assignment or worker
    /// lease carries a workspace path yet; today the only producer is operator configuration
    /// (<c>Supervisor:Runtime:WorkspacePath</c>). When neither is present the adapter refuses the start rather than
    /// falling back to the Supervisor's directory. SPEC §16.7, §27.
    /// </summary>
    public string? WorkspacePath { get; init; }

    public string? CheckpointArtifactRef { get; init; }

    /// <summary>
    /// Never renders either attempt credential. The generated record text includes every property, so one debug log
    /// or failed assertion would publish a live token; the same reason the lease records override it. SPEC §16.3.
    /// </summary>
    public override string ToString() =>
        $"AgentTask(runId={RunId}, taskId={TaskId}, attemptId={AttemptId}, " +
        $"requirementsRevision={RequirementsRevision}, " +
        $"attemptToken={(AttemptToken is null ? "none" : "present")}, " +
        $"steerKey={(SteerKey is null ? "none" : "present")})";
}
