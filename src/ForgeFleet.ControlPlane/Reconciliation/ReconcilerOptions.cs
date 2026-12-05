namespace ForgeFleet.ControlPlane.Reconciliation;

/// <summary>
/// How the deadline reconciler sweeps. A sweep is a background pass with no request to bound it, so
/// both values here exist to keep one backlog from holding the process: the interval between passes and
/// the number of runs one pass handles. SPEC §19.1, §16.5.
/// </summary>
public sealed class ReconcilerOptions
{
    public const string SectionName = "ControlPlane:Reconciler";

    /// <summary>
    /// Whether this instance sweeps. On in a normal deployment; off in a host whose tests pin state and
    /// would otherwise have a pass move it underneath them. Any number of instances may sweep at once —
    /// each run is advanced in its own locked transaction — so enabling it is safe to do more than once.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// How often a pass runs. Not aggressive: the deadline is minutes long, so a sweep that notices
    /// it within a minute is prompt enough, and a tighter loop would only add load.
    /// </summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The most runs one pass handles. Bounding it lets a backlog drain over several passes instead of
    /// holding the sweep — and the lock each run takes — for minutes on end. The next pass continues
    /// where this one stopped because the candidate query always finds the same earliest work.
    /// </summary>
    public int MaxRunsPerPass { get; set; } = 100;
}
