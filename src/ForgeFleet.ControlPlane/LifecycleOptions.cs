namespace ForgeFleet.ControlPlane;

/// <summary>
/// The lifecycle policy knobs the Control Plane applies to a run it did not create with an explicit
/// value. Today that is only the graceful-shutdown bound: a <c>Finalize</c> or <c>Cancel</c> whose
/// command carried no <c>GracePeriod</c> still has to stop within a known time, and the reconciler
/// enforces that bound. SPEC §11.2, §16.5, §16.9.
/// </summary>
/// <remarks>
/// Modelled on the CRD's <c>finalization.gracePeriodSeconds</c> in SPEC §16.9, which is illustrative
/// rather than normative; this class is where the value lives until the CRD becomes the source of
/// truth.
/// </remarks>
public sealed class LifecycleOptions
{
    public const string SectionName = "ControlPlane:Lifecycle";

    /// <summary>
    /// The grace a run gets after a <c>Finalize</c> or <c>Cancel</c> when the command did not set one.
    /// Never unbounded: the reconciler moves a <c>Finalizing</c> run past this to <c>Terminating</c>.
    /// SPEC §11.2, §16.5.
    /// </summary>
    public TimeSpan DefaultGracePeriod { get; set; } = TimeSpan.FromSeconds(120);
}
