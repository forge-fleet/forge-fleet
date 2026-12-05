using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.ControlPlane.Workspaces;

/// <summary>
/// A finished run whose provisioned workspace the Worker still has to delete: its namespace name and its
/// fencing epoch. The Worker presents the epoch it held when it provisioned, so a stale holder cannot
/// delete a namespace a later attempt owns (SPEC §11.3, LC-13).
/// </summary>
public sealed record WorkspaceCleanupCandidate(
    string RunId,
    string AttemptId,
    string WorkspaceId,
    long LeaseEpoch);
