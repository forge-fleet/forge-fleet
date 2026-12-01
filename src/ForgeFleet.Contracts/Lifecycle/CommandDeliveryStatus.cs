namespace ForgeFleet.Contracts.Lifecycle;

/// <summary>
/// Delivery state of a command. Distinct from acceptance: <c>Accepted</c> proves only
/// that the command was persisted, and <c>Applied</c> is the adapter's confirmation —
/// not proof that the agent complied. SPEC §12.3, §16.4.
/// </summary>
public enum CommandDeliveryStatus
{
    Accepted,
    Delivered,
    Acknowledged,
    Applied,
    Rejected,
    Expired,
    Failed,
}
