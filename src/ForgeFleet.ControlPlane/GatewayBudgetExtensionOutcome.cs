using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.ControlPlane;

/// <summary>
/// The Gateway's decision for a requested budget extension. An <see cref="GatewayBudgetExtensionStatus.Applied"/>
/// outcome carries the limits the Gateway actually enforced, which may be lower than requested where
/// policy clamped them, so the Control Plane records the enforced numbers rather than the request.
/// SPEC §15.2.
/// </summary>
public sealed record GatewayBudgetExtensionOutcome(
    GatewayBudgetExtensionStatus Status,
    BudgetExtension? Enforced = null)
{
    public static GatewayBudgetExtensionOutcome Applied(BudgetExtension enforced) =>
        new(GatewayBudgetExtensionStatus.Applied, enforced);

    public static GatewayBudgetExtensionOutcome BelowConsumedUsage { get; } =
        new(GatewayBudgetExtensionStatus.BelowConsumedUsage);

    public static GatewayBudgetExtensionOutcome Unavailable { get; } =
        new(GatewayBudgetExtensionStatus.Unavailable);
}
