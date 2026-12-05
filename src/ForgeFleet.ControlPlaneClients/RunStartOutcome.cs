namespace ForgeFleet.ControlPlaneClients;

/// <summary>
/// What reporting a run started produced. <see cref="Accepted"/> covers both the first report and an
/// idempotent repeat; <see cref="Fenced"/> means this caller no longer holds the run, so the Supervisor must
/// stop acting on it; <see cref="Unavailable"/> means the answer is unknown. SPEC §11.3, §11.2.
/// </summary>
public enum RunStartOutcome
{
    Accepted,
    Fenced,

    /// <summary>The runtime refused to start the run, so there is nothing to report as running. SPEC §16.3.</summary>
    Refused,

    Unavailable,
}
