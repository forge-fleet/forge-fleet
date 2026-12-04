using System.Text.Json.Serialization;
using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.ControlPlane.Deliveries;

/// <summary>
/// A worker's report that it received, and possibly applied, a delivered command. Only the
/// transitions the <see cref="CommandDelivery"/> table allows are accepted; a report that would move
/// any other way is an explicit refusal. SPEC §16.4.
/// </summary>
public sealed class CommandAcknowledgementRequest
{
    /// <summary>The lease the command was handed over on. Reported under a different lease is refused. SPEC §11.3.</summary>
    public string? LeaseId { get; init; }

    /// <summary>
    /// The fencing epoch the worker held when it received the command. A stale epoch is refused, so
    /// a partition survivor cannot acknowledge on a grant it no longer has. SPEC §11.3.
    /// </summary>
    public long LeaseEpoch { get; init; }

    /// <summary>
    /// The status the worker reached: <c>Acknowledged</c> (received) or <c>Applied</c> (adapter
    /// confirmed). <c>Failed</c> reports an attempt that did not complete. Nullable so a report that
    /// omits it is refused instead of defaulting to <c>Acknowledged</c>. SPEC §16.3, §16.4.
    /// </summary>
    public CommandDeliveryStatus? Status { get; init; }

    /// <summary>Optional outcome text from the adapter. Never treated as proof the agent complied. SPEC §12.3.</summary>
    public string? Result { get; init; }

    /// <summary>An optional stable error code for a <c>Failed</c> report. SPEC §16.11.</summary>
    public string? ErrorCode { get; init; }

    /// <summary>Present so a mistyped field is reported rather than silently defaulted. SPEC §16.3.</summary>
    [JsonExtensionData]
    public Dictionary<string, object>? UnknownFields { get; init; }
}
