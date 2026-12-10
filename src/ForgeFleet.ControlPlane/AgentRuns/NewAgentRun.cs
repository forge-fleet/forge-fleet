namespace ForgeFleet.ControlPlane.AgentRuns;

/// <summary>
/// A run the endpoint has already validated. It is the store's input, deliberately separate from the
/// HTTP request so the persistence layer never sees the wire shape or a field a client supplied. The
/// run id is absent on purpose: it is assigned by the database when the row is inserted, so neither the
/// endpoint nor a client can choose it. SPEC §9.1, §12.3, ADR-0030.
/// </summary>
public sealed record NewAgentRun
{
    /// <summary>
    /// The project the run belongs to, resolved from the authenticated identity and never from the
    /// request body. SPEC §10, §9.1, ADR-0030.
    /// </summary>
    public required long ProjectId { get; init; }

    public required long TaskId { get; init; }
    public required long RequirementsRevision { get; init; }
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
