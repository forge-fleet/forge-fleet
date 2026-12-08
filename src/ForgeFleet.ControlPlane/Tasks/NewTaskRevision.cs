using ForgeFleet.Contracts.Tasks;
using WorkTask = ForgeFleet.Contracts.Tasks.Task;
namespace ForgeFleet.ControlPlane.Tasks;

/// <summary>
/// A revision to append to an existing task. It carries no task id of its own and does not accept a
/// revision number: the store assigns the next one, so a revision can never overwrite another.
/// SPEC §11.1.
/// </summary>
public sealed record NewTaskRevision
{
    public required long TaskId { get; init; }

    /// <summary>The caller's project, so a revision cannot reach a task in another project. SPEC §10.</summary>
    public required long ProjectId { get; init; }

    /// <summary>Untrusted text, stored verbatim and never executed. SPEC §11.4.</summary>
    public required string Instruction { get; init; }

    public required string RepositoryUrl { get; init; }

    public required string Branch { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }
}
