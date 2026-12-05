using System.Text.Json.Serialization;

namespace ForgeFleet.ControlPlane.Workspaces;

/// <summary>
/// The body of <c>PUT /v1/workers/{workerId}/runs/{runId}/cleanup</c>: one step of a reclaim the Worker
/// performed, presented under the run's fencing epoch. The Worker deletes; the Control Plane records, so
/// <see cref="ForgeFleet.Contracts.Lifecycle.CleanupStatus"/> reflects a real deletion rather than an
/// assumption (SPEC §11.2, LC-13).
/// </summary>
public sealed class ReportCleanupRequest
{
    public long? LeaseEpoch { get; init; }

    /// <summary>One of <c>InProgress</c>, <c>Succeeded</c>, or <c>Failed</c>.</summary>
    public string? Status { get; init; }

    /// <summary>Why a failed reclaim failed. Recorded for the operator; never a token or secret.</summary>
    public string? Detail { get; init; }

    [JsonExtensionData]
    public Dictionary<string, object>? UnknownFields { get; init; }
}
