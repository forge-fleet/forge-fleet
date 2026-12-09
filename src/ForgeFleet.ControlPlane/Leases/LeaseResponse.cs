using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.ControlPlane.Leases;

/// <summary>
/// The grant a claimant receives. The epoch is the fencing token: it must be presented on every
/// later call, and a call without it cannot be judged. SPEC §11.3.
/// </summary>
public sealed record LeaseResponse(
    long LeaseId,
    long RunId,
    string TaskId,
    string AttemptId,
    string WorkerId,
    long LeaseEpoch,
    DateTimeOffset ExpiresAt,
    DateTimeOffset HeartbeatAt,
    string? AttemptToken,
    DateTimeOffset? CredentialExpiresAt,
    int? CredentialRequestLimit,
    int? CredentialMaxConcurrentRequests,
    long? CredentialInputTokenLimit,
    long? CredentialOutputTokenLimit,
    string? InstallationToken,
    DateTimeOffset? InstallationTokenExpiresAt)
{
    public static LeaseResponse FromDomain(LeaseClaim.Granted granted) =>
        FromDomain(granted.Lease, granted, granted.TaskId);

    public static LeaseResponse FromDomain(Lease lease, LeaseClaim.Granted? credential = null, string? taskId = null) => new(
        lease.LeaseId,
        lease.RunId,
        taskId ?? string.Empty,
        lease.AttemptId,
        lease.WorkerId,
        lease.LeaseEpoch,
        lease.ExpiresAt,
        lease.HeartbeatAt,
        credential?.CredentialToken,
        credential?.CredentialExpiresAt,
        credential?.CredentialRequestLimit,
        credential?.CredentialMaxConcurrentRequests,
        credential?.CredentialInputTokenLimit,
        credential?.CredentialOutputTokenLimit,
        credential?.InstallationToken,
        credential?.InstallationTokenExpiresAt);
}
