using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.ControlPlane.Workspaces;

/// <summary>
/// The outcome of recording a workspace name. A <c>Created</c> name is stored; a <c>Replayed</c> one is the
/// name already recorded for the run — either the same name sent twice, or a different name for a run
/// that already has one, which is refused rather than overwritten so a retry converges instead of
/// duplicating (SPEC §16.8).
/// </summary>
public abstract record RecordWorkspaceResult
{
    private RecordWorkspaceResult()
    {
    }

    public sealed record Recorded(string WorkspaceId) : RecordWorkspaceResult;

    public sealed record Conflict(string RecordedWorkspaceId) : RecordWorkspaceResult;

    public sealed record Fenced : RecordWorkspaceResult;

    public sealed record RunNotFound : RecordWorkspaceResult;
}
