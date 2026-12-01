namespace ForgeFleet.Contracts.Runtime;

/// <summary>
/// The task handed to a runtime adapter. Carries the current requirements revision and
/// the attempt-scoped credential, never the upstream model key. SPEC §16.1, LLM-01.
/// </summary>
public sealed record AgentTask
{
    public required string RunId { get; init; }
    public required string TaskId { get; init; }
    public required string AttemptId { get; init; }
    public required long RequirementsRevision { get; init; }
    public required string RepositoryUrl { get; init; }
    public required string Branch { get; init; }
    public required string Instruction { get; init; }
    public string? CheckpointArtifactRef { get; init; }
}
