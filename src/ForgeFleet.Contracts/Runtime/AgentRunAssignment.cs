namespace ForgeFleet.Contracts.Runtime;

/// <summary>
/// What the platform hands a runtime host when it starts a leased run: which run, which attempt, at which
/// fencing epoch, and the attempt-scoped credential. It is not <c>Lease</c> or <c>WorkerLease</c> because the
/// runtime side must not be able to reason about the Control Plane's rows, and it carries no upstream model
/// key (SPEC §16.1, LLM-01).
/// </summary>
public sealed record AgentRunAssignment
{
    public required long RunId { get; init; }
    public required long TaskId { get; init; }
    public required string AttemptId { get; init; }
    public required long LeaseEpoch { get; init; }
    public required long RequirementsRevision { get; init; }
    public required string RepositoryUrl { get; init; }
    public required string Branch { get; init; }
    public required string Instruction { get; init; }

    /// <summary>Opaque attempt-scoped token, when the platform issued one. Never the provider key. LLM-01.</summary>
    public string? AttemptToken { get; init; }
}
