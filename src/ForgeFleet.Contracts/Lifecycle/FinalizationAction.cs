namespace ForgeFleet.Contracts.Lifecycle;

/// <summary>
/// Constrained finalization actions. The operation never permits arbitrary shell
/// commands with Controller privileges. SPEC §12.3.
/// </summary>
public enum FinalizationAction
{
    SaveCheckpoint,
    CommitChanges,
    PushBranch,
    PublishGitHubComment,
    ReportStatus,
}
