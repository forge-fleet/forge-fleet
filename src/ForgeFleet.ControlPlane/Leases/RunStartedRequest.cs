using System.Text.Json.Serialization;

namespace ForgeFleet.ControlPlane.Leases;

/// <summary>
/// The Supervisor's claim that it started the runtime for a run it leases. The lease and epoch are required so
/// the report is fenced; a body that omits the epoch is refused rather than defaulted to zero. SPEC §11.3, §16.3.
/// </summary>
public sealed class RunStartedRequest
{
    public string? LeaseId { get; init; }
    public long? LeaseEpoch { get; init; }

    /// <summary>Present so a mistyped field is reported rather than ignored. SPEC §16.3.</summary>
    [JsonExtensionData]
    public Dictionary<string, object>? UnknownFields { get; init; }
}
