using System.Text.Json.Serialization;
using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.ControlPlane.AgentRuns;

/// <summary>
/// The client-supplied body of <c>POST /v1/agent-runs/{id}/commands</c>. Deliberately narrow:
/// the run id, command id, sequence, and actor are assigned by the server, so they are absent
/// rather than optional. A client that wants to set its own authority cannot express it here.
/// SPEC §9.1, §12.3.
/// </summary>
public sealed class SubmitCommandRequest
{
    /// <summary>
    /// The idempotency key, accepted in the body as a compatibility path. The
    /// <c>Idempotency-Key</c> header SPEC §12.3 documents is authoritative; when both are sent they
    /// must agree, and a disagreement is a <c>400</c> rather than one silently winning. Required in
    /// some form: without a key a retried request cannot be told apart from a second instruction.
    /// SPEC §12.3, §16.3, §16.4.
    /// </summary>
    public string? IdempotencyKey { get; init; }

    /// <summary>
    /// Nullable so a body that omits <c>type</c> is refused. A non-nullable enum would silently
    /// bind to <see cref="AgentCommandType.Steer"/>, turning a malformed request into a command
    /// nobody asked for. SPEC §16.3.
    /// </summary>
    public AgentCommandType? Type { get; init; }

    /// <summary>Run version the caller is acting on. A mismatch is a 409. SPEC §12.3.</summary>
    public long ExpectedRunVersion { get; init; }

    public DeliveryMode Mode { get; init; } = DeliveryMode.Enqueue;
    public string? Message { get; init; }
    public int? GracePeriodSeconds { get; init; }
    public IReadOnlyList<FinalizationAction>? Actions { get; init; }
    public long? InputTokenLimit { get; init; }
    public long? OutputTokenLimit { get; init; }
    public int? RequestLimit { get; init; }
    public int? MaxConcurrentRequests { get; init; }

    /// <summary>How long the command stays deliverable. Defaults to the server's window.</summary>
    public int? ExpiresInSeconds { get; init; }

    /// <summary>Present so a field the server refuses is reported rather than ignored. SPEC §16.3.</summary>
    [JsonExtensionData]
    public Dictionary<string, object>? UnknownFields { get; init; }
}
