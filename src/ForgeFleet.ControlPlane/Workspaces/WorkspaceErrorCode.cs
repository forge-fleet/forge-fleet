namespace ForgeFleet.ControlPlane.Workspaces;

/// <summary>Stable error codes for the workspace and cleanup surface, so a Worker branches on a code, not on prose.</summary>
public enum WorkspaceErrorCode
{
    InvalidRequest,
    Fenced,

    /// <summary>Another namespace is already recorded for this run; the first one stands.</summary>
    WorkspaceConflict,

    RunNotFound,
    RunNotFinished,

    /// <summary>No namespace was ever recorded, so there is nothing to reclaim.</summary>
    NoWorkspace,

    /// <summary>The requested cleanup step is not a move <c>CleanupTransitions</c> permits.</summary>
    CleanupTransitionRefused,
}
