namespace ForgeFleet.Contracts.Runtime;

/// <summary>
/// The task handed to a runtime adapter. Carries the current requirements revision and, when the platform issued one,
/// the attempt-scoped credential — never the upstream model key. SPEC §16.1, LLM-01.
/// </summary>
public sealed record AgentTask
{
    public required string RunId { get; init; }
    public required string TaskId { get; init; }
    public required string AttemptId { get; init; }
    public required long RequirementsRevision { get; init; }

    /// <summary>
    /// Where the agent works. Absent until the run carries a repository binding, because a Supervisor
    /// that invented a URL would start the agent on the wrong tree (SPEC §10, §12.1).
    /// </summary>
    public string? RepositoryUrl { get; init; }

    public string? Branch { get; init; }

    /// <summary>
    /// The initial instruction, when the run carries one. Absent means no instruction was recorded, not
    /// that the agent is free to guess one (SPEC §16.1).
    /// </summary>
    public string? Instruction { get; init; }

    /// <summary>
    /// The opaque attempt-scoped token the adapter presents to the Gateway. It is not the provider key: a Supervisor
    /// that forwarded the key would break LLM-01, so this field carries only what the platform minted for the attempt.
    /// </summary>
    public string? AttemptToken { get; init; }

    public string? CheckpointArtifactRef { get; init; }
}
