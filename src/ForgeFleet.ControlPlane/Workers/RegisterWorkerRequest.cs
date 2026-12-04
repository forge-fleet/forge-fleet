using System.Text.Json.Serialization;
using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.ControlPlane.Workers;

/// <summary>
/// The body of <c>PUT /v1/workers/{workerId}</c>. The worker id is not here on purpose: it comes from
/// the path and must equal the caller's identity, so a worker can never register under another's name
/// (SPEC §9.1, ADR-0025).
/// </summary>
public sealed class RegisterWorkerRequest
{
    /// <summary>
    /// The state to register in. Omitted defaults to <see cref="WorkerState.Ready"/>; only
    /// <c>Ready</c> and <c>Draining</c> are accepted, because <c>Unready</c> is the platform's verdict
    /// and a worker that could set it could also clear it (ADR-0025).
    /// </summary>
    public WorkerState? State { get; init; }

    /// <summary>What the worker can offer. Omitted means it advertises nothing.</summary>
    public IReadOnlyList<string>? Capabilities { get; init; }

    /// <summary>The egress policy revision the worker has applied, or null until one exists. SPEC §18.</summary>
    public long? EgressPolicyRevision { get; init; }

    /// <summary>Present so a mistyped field is reported rather than silently ignored. SPEC §16.3.</summary>
    [JsonExtensionData]
    public Dictionary<string, object>? UnknownFields { get; init; }
}
