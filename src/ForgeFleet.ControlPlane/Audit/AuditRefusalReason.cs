using ForgeFleet.Contracts.Audit;
using ForgeFleet.ControlPlane.Authorization;

namespace ForgeFleet.ControlPlane.Audit;

/// <summary>
/// The audit reason for a capability refusal, named per capability so the row answers "which authority was
/// missing" without a second field to join on. The HTTP body keeps the single <c>CapabilityRequired</c>
/// reason plus the <c>capability</c> field ([ADR-0031](../../../../docs/adr/0031-capabilities-as-authorization-policies.md));
/// this is the audit vocabulary, which a query filters on. SPEC §9.1, LC-08.
/// </summary>
public static class AuditRefusalReason
{
    public static string ForMissingCapability(string capability) => capability switch
    {
        ControlPlaneCapabilities.Budget => AuditDecisionReason.BudgetCapabilityRequired,
        ControlPlaneCapabilities.Kill => AuditDecisionReason.KillCapabilityRequired,
        ControlPlaneCapabilities.Steer => AuditDecisionReason.SteerCapabilityRequired,
        ControlPlaneCapabilities.Checkpoint => AuditDecisionReason.CheckpointCapabilityRequired,
        ControlPlaneCapabilities.Finalize => AuditDecisionReason.FinalizeCapabilityRequired,
        ControlPlaneCapabilities.Workers => AuditDecisionReason.WorkersCapabilityRequired,
        ControlPlaneCapabilities.Tasks => AuditDecisionReason.TasksCapabilityRequired,
        _ => AuditDecisionReason.CapabilityRequired,
    };
}
