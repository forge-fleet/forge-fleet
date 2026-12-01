namespace ForgeFleet.Contracts.Runtime;

/// <summary>
/// Result of a delivery attempt. <paramref name="Status"/> is the honest status of the
/// attempt; it is not a claim that the agent complied. SPEC §12.3.
/// </summary>
public sealed record DeliveryResult(DeliveryStatus Status, string? Detail = null, string? ErrorCode = null);
