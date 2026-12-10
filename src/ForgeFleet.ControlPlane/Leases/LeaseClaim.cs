using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.Contracts.Runtime;

namespace ForgeFleet.ControlPlane.Leases;

/// <summary>
/// The outcome of asking for work. "Nothing to claim" is a separate case from "granted" because a
/// polling worker must be able to tell them apart without treating an empty queue as an error.
/// SPEC §11.3.
/// </summary>
public abstract record LeaseClaim
{
    private LeaseClaim()
    {
    }

    /// <summary>
    /// A lease was inserted and the run moved <c>Pending → Starting</c> in the same transaction.
    /// <paramref name="InstallationToken"/> is the run's GitHub App installation token, present only when the
    /// run has a repository binding and this host mints: it is handed over once, here, and never stored in
    /// plaintext. ADR-0039.
    /// </summary>
    public sealed record Granted(
        Lease Lease,
        long TaskId = 0,
        long RequirementsRevision = 0,
        string RepositoryUrl = "",
        string Branch = "",
        string Instruction = "",
        string? CredentialToken = null,
        DateTimeOffset? CredentialExpiresAt = null,
        int? CredentialRequestLimit = null,
        int? CredentialMaxConcurrentRequests = null,
        long? CredentialInputTokenLimit = null,
        long? CredentialOutputTokenLimit = null,
        string? InstallationToken = null,
        DateTimeOffset? InstallationTokenExpiresAt = null,
        string? SteerKey = null) : LeaseClaim
    {
        /// <summary>
        /// Never prints either credential. A record's generated <c>ToString()</c> includes every positional
        /// property, so one debug log or one failed assertion that renders this value would publish a live token.
        /// Same reason <see cref="Integrations.InstallationToken"/> overrides it. ADR-0039.
        /// </summary>
        public override string ToString() =>
            $"Granted(leaseId={Lease.LeaseId}, runId={Lease.RunId}, epoch={Lease.LeaseEpoch}, " +
            $"taskId={TaskId}, requirementsRevision={RequirementsRevision}, " +
            $"attemptToken={(CredentialToken is null ? "none" : "present")}, " +
            $"installationToken={(InstallationToken is null ? "none" : "present")}, " +
            $"steerKey={(SteerKey is null ? "none" : "present")})";
    }

    /// <summary>
    /// The claim was refused because a credential could not be minted. <paramref name="Reason"/> is the
    /// machine-readable code the endpoint reports, so a caller can tell an LLM credential failure from a
    /// GitHub one without reading prose. The run was requeued and is claimable again either way.
    /// </summary>
    public sealed record CredentialFailure(string Detail, string Reason) : LeaseClaim;

    /// <summary>No <c>Pending</c> run was available. Answered as <c>204</c>, not an error.</summary>
    public sealed record NothingAvailable : LeaseClaim;

    public static LeaseClaim Nothing { get; } = new NothingAvailable();
}
