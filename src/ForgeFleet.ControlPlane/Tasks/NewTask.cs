using ForgeFleet.Contracts.Tasks;
using WorkTask = ForgeFleet.Contracts.Tasks.Task;
namespace ForgeFleet.ControlPlane.Tasks;

/// <summary>
/// A task the endpoint has already validated, with the project resolved from the authenticated
/// identity rather than the body. It is the store's input, separate from the HTTP request so
/// persistence never sees the wire shape. The task id is absent on purpose: the database assigns it.
/// SPEC §11.1, §11.4, ADR-0030.
/// </summary>
public sealed record NewTask
{
    public required long ProjectId { get; init; }

    /// <summary>Untrusted text, stored verbatim and never executed. SPEC §11.4.</summary>
    public required string Instruction { get; init; }

    public required string RepositoryUrl { get; init; }

    public required string Branch { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>Audit only. The authenticated actor the allow is recorded for. SPEC §9.1.</summary>
    public required string ActorId { get; init; }
}
