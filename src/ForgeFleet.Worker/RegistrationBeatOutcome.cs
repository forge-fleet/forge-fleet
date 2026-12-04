namespace ForgeFleet.Worker;

/// <summary>
/// What one registration heartbeat told the loop to do. <c>Draining</c> and <c>Unavailable</c> are
/// separate because they end differently: a drain is a decision to stop, while an unconfirmed beat is
/// a reason to wait and ask again. SPEC §19, ADR-0025.
/// </summary>
public enum RegistrationBeatOutcome
{
    /// <summary>The registration is live; the loop may claim work.</summary>
    Ready,

    /// <summary>The platform assigned Draining, so the loop stops claiming and shuts down.</summary>
    Draining,

    /// <summary>The beat and a re-registration both failed; the loop takes no new work and retries.</summary>
    Unavailable,
}
