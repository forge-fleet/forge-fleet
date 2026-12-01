namespace ForgeFleet.Contracts.Runtime;

/// <summary>
/// Result status of a delivery attempt. <c>Accepted</c> means persisted, not executed;
/// <c>Applied</c> means the adapter applied the instruction, not that the agent
/// complied. SPEC §12.3.
/// </summary>
public enum DeliveryStatus
{
    Accepted,
    Delivered,
    Acknowledged,
    Applied,
    Rejected,
    Expired,
    Failed,
}
