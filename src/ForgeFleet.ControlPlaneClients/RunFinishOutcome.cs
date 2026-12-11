namespace ForgeFleet.ControlPlaneClients;

/// <summary>
/// What reporting a run finished produced. <see cref="Accepted"/> covers both the first report and an idempotent
/// repeat; <see cref="Fenced"/> means this caller no longer holds the run, so the Supervisor must stop acting on
/// it; <see cref="Unavailable"/> means the answer is unknown. SPEC §11.2, §11.3.
/// </summary>
public enum RunFinishOutcome
{
    Accepted,
    Fenced,
    Unavailable,
}
