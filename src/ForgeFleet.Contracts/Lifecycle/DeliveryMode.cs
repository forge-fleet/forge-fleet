namespace ForgeFleet.Contracts.Lifecycle;

/// <summary>
/// Delivery intent for a steering instruction. An unsupported mode is an explicit
/// capability error, never a silent substitution. SPEC §16.3.
/// </summary>
public enum DeliveryMode
{
    Immediate,
    Enqueue,
    RestartFromCheckpoint,
}
