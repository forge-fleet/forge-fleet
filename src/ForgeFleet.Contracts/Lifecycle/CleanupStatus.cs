namespace ForgeFleet.Contracts.Lifecycle;

/// <summary>
/// Progress of resource reclamation after a terminal outcome. SPEC §11.2.
/// </summary>
public enum CleanupStatus
{
    Pending,
    InProgress,
    Succeeded,
    Failed,
}
