using System.Text.Json.Serialization;

namespace ForgeFleet.ControlPlane.Projects;

/// <summary>
/// The client-supplied body of <c>POST /v1/projects</c>. Deliberately narrow: the project id, the
/// owner, and the creation time are assigned by the server, so they are absent rather than optional
/// and cannot appear as unknown fields a client believes it set. SPEC §9.1, §16.3, ADR-0030.
/// </summary>
public sealed class CreateProjectRequest
{
    public string? DisplayName { get; init; }

    /// <summary>Present so a field the server refuses is reported rather than ignored. SPEC §16.3.</summary>
    [JsonExtensionData]
    public Dictionary<string, object>? UnknownFields { get; init; }
}
