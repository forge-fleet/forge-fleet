namespace ForgeFleet.Contracts.Audit;

/// <summary>
/// Why an <see cref="AuditEvent"/> was written. The names are the stable values an operator queries on,
/// so they live in code rather than in the table: a database of reasons could not be verified against
/// SPEC §27 and a reader could no longer switch exhaustively. SPEC §9.1, §12.3, LC-08.
/// </summary>
/// <remarks>
/// A refusal names the capability the caller lacked — <c>BudgetCapabilityRequired</c>, not a bare
/// <c>CapabilityRequired</c> — so "every budget refusal" is one predicate. The HTTP body keeps the
/// single <c>CapabilityRequired</c> reason plus a <c>capability</c> field
/// ([ADR-0031](../../../docs/adr/0031-capabilities-as-authorization-policies.md)); the audit row is a
/// different consumer asking a different question, so it names the authority in the row itself.
/// </remarks>
public static class AuditDecisionReason
{
    /// <summary>The caller held the capability the action required.</summary>
    public const string CapabilityGranted = nameof(CapabilityGranted);

    /// <summary>
    /// The command type named no capability policy, so it was refused rather than allowed by default.
    /// SPEC §9.1, ADR-0031.
    /// </summary>
    public const string CapabilityPolicyMissing = nameof(CapabilityPolicyMissing);

    /// <summary>A refusal whose capability is not one this build classifies. SPEC §9.1.</summary>
    public const string CapabilityRequired = nameof(CapabilityRequired);

    public const string BudgetCapabilityRequired = nameof(BudgetCapabilityRequired);
    public const string KillCapabilityRequired = nameof(KillCapabilityRequired);
    public const string SteerCapabilityRequired = nameof(SteerCapabilityRequired);
    public const string CheckpointCapabilityRequired = nameof(CheckpointCapabilityRequired);
    public const string FinalizeCapabilityRequired = nameof(FinalizeCapabilityRequired);
    public const string WorkersCapabilityRequired = nameof(WorkersCapabilityRequired);

    /// <summary>Creating a task, the authority intake requires. SPEC §11.1, ADR-0031.</summary>
    public const string TasksCapabilityRequired = nameof(TasksCapabilityRequired);
}
