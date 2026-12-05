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

    /// <summary>
    /// A command that was accepted but can never be handed over because a higher-precedence command
    /// ended the run first — a <c>Finalize</c> queued while <c>Running</c> that a <c>Kill</c> overtook
    /// before it was delivered (SPEC §9.1, §16.2). Terminal: unlike <see cref="Failed"/> it is never
    /// retried, because the worker must not perform finalization work on a run that was killed.
    /// </summary>
    Superseded,
}
