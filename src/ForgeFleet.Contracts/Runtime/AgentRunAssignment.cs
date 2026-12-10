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

    /// <summary>Opaque attempt-scoped key for the Pi extension's loopback steering channel. Never the provider key.</summary>
    public string? SteerKey { get; init; }

    /// <summary>
    /// Never renders either attempt credential. A generated record text would include both positional values, and this
    /// object crosses the Supervisor boundary. SPEC §16.3, LLM-01.
    /// </summary>
    public override string ToString() =>
        $"AgentRunAssignment(runId={RunId}, taskId={TaskId}, attemptId={AttemptId}, leaseEpoch={LeaseEpoch}, " +
        $"requirementsRevision={RequirementsRevision}, " +
        $"attemptToken={(AttemptToken is null ? "none" : "present")}, " +
        $"steerKey={(SteerKey is null ? "none" : "present")})";
}
