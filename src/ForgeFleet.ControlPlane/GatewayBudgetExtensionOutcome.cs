namespace ForgeFleet.ControlPlane;

/// <summary>The Gateway's explicit decision for a requested budget extension.</summary>
public enum GatewayBudgetExtensionOutcome
{
    Applied,
    BelowConsumedUsage,
    Unavailable,
}
