using System.Text.Json.Serialization;

namespace ForgeFleet.ControlPlane.Workspaces;

/// <summary>
/// The body of <c>PUT /v1/workers/{workerId}/runs/{runId}/workspace</c>: the name the Worker created for
/// the run, presented under the lease epoch it provisioned at. The name is reported rather than chosen by
/// the Control Plane, because the Worker is the party that holds the cluster authority and renders the
/// fixed template (SPEC §11.3, §16.8).
/// </summary>
public sealed class RecordWorkspaceRequest
{
    /// <summary>The fencing epoch the caller holds. Required; a missing fence is refused, never defaulted.</summary>
    public long? LeaseEpoch { get; init; }

    /// <summary>The namespace this Worker created for the run.</summary>
    public string? WorkspaceId { get; init; }

    /// <summary>Present so a mistyped field is reported rather than silently ignored. SPEC §16.3.</summary>
    [JsonExtensionData]
    public Dictionary<string, object>? UnknownFields { get; init; }
}
