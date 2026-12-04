using System.Text.Json.Serialization;

namespace ForgeFleet.ControlPlane.Leases;

/// <summary>The heartbeat body: the fencing epoch the caller holds. SPEC §11.3.</summary>
public sealed class HeartbeatRequest
{
    public long LeaseEpoch { get; init; }

    /// <summary>Present so a mistyped field is reported rather than silently defaulted. SPEC §16.3.</summary>
    [JsonExtensionData]
    public Dictionary<string, object>? UnknownFields { get; init; }
}
