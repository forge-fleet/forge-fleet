namespace ForgeFleet.Contracts.Tasks;

/// <summary>
/// One immutable revision of a task's requirements. A revision is numbered per task and never changes
/// after it is written: a changed instruction is a new row with a higher number, so a run that executed
/// revision 2 can always be read against the instruction it actually received. SPEC §11.1, §11.4.
/// </summary>
/// <remarks>
/// <see cref="Instruction"/> is untrusted input. It is stored verbatim and never executed, parsed, or
/// interpreted by the Control Plane; the platform records what the operator asked for and nothing more.
/// SPEC §11.4.
/// </remarks>
/// <param name="RequirementsRevision">The revision number, dense from 1, assigned by the store.</param>
/// <param name="Instruction">The operator's instruction, stored verbatim as untrusted text. SPEC §11.4.</param>
/// <param name="RepositoryUrl">Where the work must be done. SPEC §11.1.</param>
/// <param name="Branch">The branch the work targets. SPEC §11.1.</param>
/// <param name="CreatedAt">When the revision was persisted.</param>
public sealed record TaskRevision(
    long TaskId,
    long RequirementsRevision,
    string Instruction,
    string RepositoryUrl,
    string Branch,
    DateTimeOffset CreatedAt)
{
    /// <summary>The revision number a task's first revision carries. SPEC §11.1.</summary>
    public const long FirstRevision = 1;
}
