using ForgeFleet.Contracts.Lifecycle;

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

    /// <summary>A lease was inserted and the run moved <c>Pending → Starting</c> in the same transaction.</summary>
    public sealed record Granted(
        Lease Lease,
        string TaskId = "",
        string? CredentialToken = null,
        DateTimeOffset? CredentialExpiresAt = null,
        int? CredentialRequestLimit = null,
        int? CredentialMaxConcurrentRequests = null,
        long? CredentialInputTokenLimit = null,
        long? CredentialOutputTokenLimit = null) : LeaseClaim;

    public sealed record GatewayFailure(string Detail) : LeaseClaim;

    /// <summary>No <c>Pending</c> run was available. Answered as <c>204</c>, not an error.</summary>
    public sealed record NothingAvailable : LeaseClaim;

    public static LeaseClaim Nothing { get; } = new NothingAvailable();
}
