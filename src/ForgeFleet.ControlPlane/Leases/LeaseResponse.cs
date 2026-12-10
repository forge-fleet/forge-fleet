using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.ControlPlane.Leases;

/// <summary>
/// The grant a claimant receives. The epoch is the fencing token: it must be presented on every
/// later call, and a call without it cannot be judged. SPEC §11.3.
/// </summary>
public sealed record LeaseResponse(
    long LeaseId,
    long RunId,
    long TaskId,
    long RequirementsRevision,
    string RepositoryUrl,
    string Branch,
    string Instruction,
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
    DateTimeOffset? InstallationTokenExpiresAt,
    string? SteerKey)
{
    /// <summary>
    /// Never prints a plaintext credential. This is the response body the claim endpoint returns, and a generated
    /// record text includes every positional value; one debug log or failed assertion would publish live material.
    /// SPEC §11.3, LLM-01, ADR-0043.
    /// </summary>
    public override string ToString() =>
        $"LeaseResponse(leaseId={LeaseId}, runId={RunId}, epoch={LeaseEpoch}, " +
        $"attemptToken={(AttemptToken is null ? "none" : "present")}, " +
        $"installationToken={(InstallationToken is null ? "none" : "present")}, " +
        $"steerKey={(SteerKey is null ? "none" : "present")})";

    public static LeaseResponse FromDomain(LeaseClaim.Granted granted) =>
        FromDomain(granted.Lease, granted);

    public static LeaseResponse FromDomain(Lease lease, LeaseClaim.Granted? credential = null) => new(
        lease.LeaseId,
        lease.RunId,
        credential?.TaskId ?? 0,
        credential?.RequirementsRevision ?? 0,
        credential?.RepositoryUrl ?? string.Empty,
        credential?.Branch ?? string.Empty,
        credential?.Instruction ?? string.Empty,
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
        credential?.InstallationTokenExpiresAt,
        credential?.SteerKey);
}
