namespace ForgeFleet.ControlPlane.AgentRuns;

/// <summary>
/// Why a create was refused as sent, as opposed to conflicting with an existing run. Both are
/// explicit errors rather than silent substitutions, and both map to an
/// <see cref="AgentRunErrorCode"/> on the wire. SPEC §16.3.
/// </summary>
public enum CreateRunRejectionReason
{
    /// <summary>
    /// A fresh run would be born expired, because its deadline is not after the server's clock.
    /// Every attempt has a bounded lifetime that starts when it is created, so this is a caller
    /// error rather than a run. SPEC §3.
    /// </summary>
    DeadlineNotInFuture,
}
