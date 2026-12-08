namespace ForgeFleet.ControlPlane.Persistence;

/// <summary>
/// The persisted <c>TaskRevision</c> row from SPEC §10. One row per revision, keyed by
/// <c>(TaskId, RequirementsRevision)</c>, so a revision is immutable by construction: a changed
/// instruction is an insert at the next number, never an update of an existing row. SPEC §10, §11.1.
/// </summary>
public sealed class TaskRevisionRecord
{
    public long TaskId { get; set; }

    /// <summary>The revision number, dense from 1 within one task. SPEC §11.1.</summary>
    public long RequirementsRevision { get; set; }

    /// <summary>
    /// The operator's instruction, stored verbatim as untrusted text and never executed by the Control
    /// Plane. It is intentionally unbounded: an instruction is not an identifier and must not be
    /// truncated. SPEC §11.4.
    /// </summary>
    public string Instruction { get; set; } = null!;

    public string RepositoryUrl { get; set; } = null!;

    public string Branch { get; set; } = null!;

    public DateTimeOffset CreatedAt { get; set; }
}
