namespace ForgeFleet.Integrations;

/// <summary>
/// What a revoke attempt achieved. Distinguishes "GitHub no longer accepts it" from "I could not ask",
/// because the first lets a run be reported clean and the second must be retried. SPEC §18.1, ADR-0039.
/// </summary>
public abstract record InstallationTokenRevocation
{
    private InstallationTokenRevocation()
    {
    }

    /// <summary>GitHub accepted the revoke and the token is dead.</summary>
    public sealed record Revoked : InstallationTokenRevocation;

    /// <summary>
    /// GitHub already rejected the token as invalid, which is the same end state as a fresh revoke. A
    /// revoke of an expired token is a success, not an error to raise.
    /// </summary>
    public sealed record AlreadyInvalid : InstallationTokenRevocation;

    /// <summary>
    /// The revoke could not be delivered, so the token may still be live. The caller retries; it must not
    /// report the credential as withdrawn.
    /// </summary>
    public sealed record Unavailable(string Detail) : InstallationTokenRevocation;
}
