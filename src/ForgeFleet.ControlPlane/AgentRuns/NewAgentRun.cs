namespace ForgeFleet.ControlPlane.AgentRuns;

/// <summary>
/// A run the endpoint has already validated and given a server-assigned id and state. It is the
/// store's input, deliberately separate from the HTTP request so the persistence layer never sees
/// the wire shape or a field a client supplied. SPEC §9.1, §12.3.
/// </summary>
public sealed record NewAgentRun
{
    public required string RunId { get; init; }
    public required string TaskId { get; init; }
    public required string AgentId { get; init; }
    public required string AttemptId { get; init; }

    /// <summary>Server-resolved from the request's deadline or duration, never trusted as a field.</summary>
    public required DateTimeOffset Deadline { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>Scoped to the attempt: it exists to recognize a retry of <em>this</em> create. SPEC §16.4.</summary>
    public required string IdempotencyKey { get; init; }

    /// <summary>Audit only. Recorded on the started event, never used as an identity. SPEC §9.1.</summary>
    public required string ActorId { get; init; }
}
