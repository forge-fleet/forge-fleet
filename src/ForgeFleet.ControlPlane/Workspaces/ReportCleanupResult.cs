using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.ControlPlane.Workspaces;

/// <summary>
/// The outcome of recording one cleanup step. The step is applied only through
/// <see cref="CleanupTransitions"/>, so a Worker that reports <c>Succeeded</c> from <c>Pending</c> is
/// refused rather than skipping <c>InProgress</c> (SPEC §11.2, LC-13).
/// </summary>
public abstract record ReportCleanupResult
{
    private ReportCleanupResult()
    {
    }

    public sealed record Recorded(CleanupStatus Status) : ReportCleanupResult;

    /// <summary>The move the Worker asked for is not one the table permits from the current status.</summary>
    public sealed record TransitionRefused(CleanupStatus Status) : ReportCleanupResult;

    public sealed record Fenced : ReportCleanupResult;

    public sealed record RunNotFound : ReportCleanupResult;

    /// <summary>The run is not <c>Finished</c>, so there is nothing it should be reclaiming.</summary>
    public sealed record NotFinished : ReportCleanupResult;

    /// <summary>The run was never provisioned, so there is no namespace to reclaim.</summary>
    public sealed record NoWorkspace : ReportCleanupResult;
}
