using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.ControlPlane.Projects;

/// <summary>
/// The body of a successful <c>POST /v1/projects</c>, projected from the persisted row. SPEC §9.1,
/// ADR-0030.
/// </summary>
public sealed record ProjectResponse(
    long ProjectId,
    string OwnerActorId,
    string DisplayName,
    DateTimeOffset CreatedAt)
{
    public static ProjectResponse FromDomain(Project project) => new(
        project.ProjectId,
        project.OwnerActorId,
        project.DisplayName,
        project.CreatedAt);
}
