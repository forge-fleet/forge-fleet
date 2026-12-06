using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.ControlPlane.Projects;

/// <summary>
/// The persistence boundary for projects. Ownership is the membership model of
/// [ADR-0030](../../../../docs/adr/0030-project-binding-and-scoped-run-reads.md), so the only read is
/// "a project this actor owns": a project id from a token is a request, and this lookup is what turns
/// it into a grant. SPEC §9.1.
/// </summary>
public interface IProjectStore
{
    /// <summary>Persists a new project owned by <see cref="NewProject.OwnerActorId"/>. SPEC §9.1.</summary>
    Task<Project> CreateAsync(NewProject project, CancellationToken cancellationToken);

    /// <summary>
    /// The project, or <see langword="null"/> when it does not exist or is owned by another actor. The
    /// two cases are one answer on purpose: a caller must not learn that an id names somebody else's
    /// project. SPEC §9.1, §12.3.
    /// </summary>
    Task<Project?> FindOwnedAsync(long projectId, string ownerActorId, CancellationToken cancellationToken);
}
