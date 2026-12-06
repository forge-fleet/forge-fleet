using System.ComponentModel.DataAnnotations.Schema;

namespace ForgeFleet.ControlPlane.Persistence;

/// <summary>
/// The persisted <c>Project</c> row from SPEC §10. A run is bound to one project, and a project is
/// owned by exactly one actor for this milestone, so the owner column is the membership the scoped
/// reads are derived from ([ADR-0030](../../../../docs/adr/0030-project-binding-and-scoped-run-reads.md)).
/// </summary>
public sealed class ProjectRecord
{
    /// <summary>Database-assigned identity. A project id is opaque to callers, so a monotonic key is
    /// enough; ownership, not unpredictability, is what keeps one project out of another. SPEC §9.1.</summary>
    [DatabaseGenerated(DatabaseGeneratedOption.Identity)]
    public long ProjectId { get; set; }

    /// <summary>
    /// The authenticated actor that created the project. It is the whole membership model for now, so
    /// a caller acts in a project only when this value equals the token's subject. SPEC §9.1.
    /// </summary>
    public string OwnerActorId { get; set; } = null!;

    public string DisplayName { get; set; } = null!;
    public DateTimeOffset CreatedAt { get; set; }
}
