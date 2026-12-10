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
    long TaskId = 0,
    long RequirementsRevision = 0,
    string RepositoryUrl = "",
    string Branch = "",
    string Instruction = "",
    string? InstallationToken = null,
    DateTimeOffset? InstallationTokenExpiresAt = null,
    string? SteerKey = null)
{
    /// <summary>
    /// Never prints either credential, for the same reason <see cref="Leases.LeaseClaim"/> does not: a record's
    /// generated <c>ToString()</c> renders every positional property, and a worker log line would publish a live
    /// token. ADR-0039.
    /// </summary>
    public override string ToString() =>
        $"WorkerLease(leaseId={LeaseId}, runId={RunId}, epoch={LeaseEpoch}, expires={ExpiresAt:O}, " +
        $"taskId={TaskId}, requirementsRevision={RequirementsRevision}, " +
        $"attemptToken={(AttemptToken is null ? "none" : "present")}, " +
        $"installationToken={(InstallationToken is null ? "none" : "present")}, " +
        $"steerKey={(SteerKey is null ? "none" : "present")})";
}
