namespace ForgeFleet.ControlPlaneClients;

/// <summary>
/// What one acknowledgement produced. <see cref="Fenced"/> means the lease is no longer this worker's,
/// so it must stop acting on the run; <see cref="Refused"/> means the Control Plane answered but declined
/// the transition, which is not the same as a lost lease. SPEC §11.3, §16.4.
/// </summary>
public enum CommandAcknowledgementOutcome
{
    Accepted,
    Fenced,
    Refused,
    Unavailable,
}
