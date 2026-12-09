namespace ForgeFleet.Integrations;

/// <summary>
/// Withdraws an installation token before its own expiry. GitHub authenticates the revoke with the token
/// being revoked, so this interface takes the plaintext: the caller that can open a sealed credential is
/// the only one that can call it, and a caller that never held a token cannot revoke one it does not know.
/// SPEC §18.1, ADR-0039.
/// </summary>
public interface IGitHubTokenRevoker
{
    /// <summary>
    /// Revokes <paramref name="token"/>. A token GitHub already considers gone is success — the desired
    /// end state — and a transport failure is reported so the caller can retry rather than assume the
    /// token is dead.
    /// </summary>
    Task<InstallationTokenRevocation> RevokeAsync(string token, CancellationToken cancellationToken);
}
