namespace ForgeFleet.Worker;

/// <summary>
/// A finished run whose namespace this Worker still has to delete, as the Control Plane reports it. The
/// epoch is the run's current fence, which the Worker presents when it reports each cleanup step.
/// </summary>
public sealed record WorkspaceCleanupWork(string RunId, string AttemptId, string WorkspaceId, long LeaseEpoch);
