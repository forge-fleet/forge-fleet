using System.Text.Json.Serialization;

namespace ForgeFleet.ControlPlane.AgentRuns;

/// <summary>
/// The client-supplied body of <c>POST /v1/agent-runs</c>. Deliberately narrow: the run id,
/// state, version, lease epoch, creation time, and cleanup status are assigned by the server, so
/// they are absent rather than optional and cannot appear as unknown fields a client believes it
/// set. The idempotency key travels in the <c>Idempotency-Key</c> header, as SPEC §12.3 documents,
/// so there is one source for it rather than two that could disagree. SPEC §9.1, §12.3, §16.4.
/// </summary>
public sealed class CreateAgentRunRequest
{
    /// <summary>The minted task key this run executes. SPEC §10.</summary>
    public long? TaskId { get; init; }

    /// <summary>
    /// The immutable requirements revision the run must execute. It must be the task's current revision;
    /// a superseded revision is refused rather than silently upgraded. SPEC §11.1, §11.4.
    /// </summary>
    public long? RequirementsRevision { get; init; }

    public string? AgentId { get; init; }

    /// <summary>
    /// The attempt this run executes. It is the natural key for "one run per attempt": a second
    /// create for the same attempt is a duplicate even under a different idempotency key.
    /// SPEC §10, §16.4.
    /// </summary>
    public string? AttemptId { get; init; }

    /// <summary>
    /// Lifetime in minutes. Exactly one of this and <see cref="Deadline"/> may be supplied; both is
    /// refused. Omitting both takes the server's default lifetime, which is still a bound rather
    /// than an unbounded run (SPEC §3).
    /// </summary>
    public int? DurationMinutes { get; init; }

    /// <summary>Absolute deadline. Refused when it is already past or when both forms are supplied.</summary>
    public DateTimeOffset? Deadline { get; init; }

    /// <summary>Present so a field the server refuses is reported rather than ignored. SPEC §16.3.</summary>
    [JsonExtensionData]
    public Dictionary<string, object>? UnknownFields { get; init; }
}
