namespace ForgeFleet.ControlPlaneClients;

/// <summary>
/// A granted lease, as the Worker needs it. Deliberately not <c>Contracts.Lease</c>: the Worker only
/// ever knows what the API told it, and it has no way to reconstruct the Control Plane's rows.
/// SPEC §11.3.
/// </summary>
public sealed record WorkerLease(
    long LeaseId,
    long RunId,
    long LeaseEpoch,
    DateTimeOffset ExpiresAt,
    string? AttemptToken = null,
    string AttemptId = "",
    string TaskId = "",
    string? InstallationToken = null,
    DateTimeOffset? InstallationTokenExpiresAt = null);
