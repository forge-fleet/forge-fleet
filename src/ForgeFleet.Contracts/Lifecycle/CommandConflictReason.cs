namespace ForgeFleet.Contracts.Lifecycle;

/// <summary>
/// Why a command could not be applied to the run as it stands. A conflict changes nothing:
/// the caller re-reads the run and decides whether to retry. SPEC §12.3.
/// </summary>
public enum CommandConflictReason
{
    /// <summary>The command was written against a different run version. SPEC §12.3.</summary>
    VersionMismatch,

    /// <summary>
    /// The state machine has no edge from the run's current state to the state the command
    /// asks for. Acceptance and the transition table are separate rules, so a command can
    /// pass the first and still be refused by the second. SPEC §11.2.
    /// </summary>
    IllegalTransition,

    /// <summary>
    /// The idempotency key or command id is already recorded against a different command.
    /// Answering with the stored decision would report an outcome for a command that was
    /// never applied. SPEC §16.4.
    /// </summary>
    IdempotencyKeyReuse,
}
