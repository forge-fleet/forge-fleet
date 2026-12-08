using System.Text.Json.Serialization;

using ForgeFleet.Contracts.Tasks;
using WorkTask = ForgeFleet.Contracts.Tasks.Task;
namespace ForgeFleet.ControlPlane.Tasks;

/// <summary>
/// The client-supplied body of <c>POST /v1/projects/{projectId}/tasks</c>. The task id, its state, and
/// the revision number are assigned by the server, so they are absent rather than optional and cannot
/// appear as fields a client believes it set. SPEC §11.1, §16.3.
/// </summary>
public sealed class CreateTaskRequest
{
    /// <summary>
    /// The operator's instruction. Stored verbatim as untrusted input and never executed by the Control
    /// Plane. SPEC §11.4.
    /// </summary>
    public string? Instruction { get; init; }

    public string? RepositoryUrl { get; init; }

    public string? Branch { get; init; }

    /// <summary>Present so a field the server refuses is reported rather than ignored. SPEC §16.3.</summary>
    [JsonExtensionData]
    public Dictionary<string, object>? UnknownFields { get; init; }
}
