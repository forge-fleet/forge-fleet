namespace ForgeFleet.ControlPlane.Deliveries;

/// <summary>Whether the store found the command to report on. SPEC §12.3 (404).</summary>
public enum CommandAcknowledgementOutcome
{
    Recorded,
    CommandNotFound,
    RunNotFound,

    /// <summary>The report names a lease that is not the command's delivery grant, or a stale epoch. SPEC §11.3.</summary>
    Refused,

    /// <summary>
    /// The command is already in a state the report cannot move: a duplicate report after a terminal
    /// status, or a status the table does not allow from the current one. SPEC §16.4.
    /// </summary>
    NotAllowed,

    /// <summary>
    /// This grant never received the command, so there is no delivery to advance. A report must not
    /// create the row as if a hand-over had happened. SPEC §16.4.
    /// </summary>
    NotDelivered,
}
