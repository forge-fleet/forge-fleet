using ForgeFleet.Contracts.Lifecycle;
namespace ForgeFleet.ControlPlane.GitHub;

/// <summary>
/// What the Control Plane's GitHub credential surface achieved for one run. A mint and a revoke are
/// separate outcomes because the caller acts on them differently: a failed mint refuses a claim and leaves
/// the run claimable, while a failed revoke must be retried without pretending the token is gone.
/// ADR-0039.
/// </summary>
public abstract record GitHubCredentialOutcome
{
    private GitHubCredentialOutcome()
    {
    }

    /// <summary>
    /// A token was minted and sealed. <paramref name="Token"/> is the raw credential, handed straight into the
    /// response that minted it; <paramref name="Sealed"/> is what the run row keeps so the token can later be
    /// revoked from any instance.
    /// </summary>
    public sealed record Minted(string Token, GitHubInstallationCredential Sealed) : GitHubCredentialOutcome
    {
        /// <summary>
        /// Never prints the token. A record's generated <c>ToString()</c> includes every positional property, so
        /// one debug log, exception message, or xUnit failure that renders this value would publish a live
        /// credential — which is exactly what <see cref="ForgeFleet.Integrations.InstallationToken"/> guards
        /// against by overriding it too. ADR-0039.
        /// </summary>
        public override string ToString() =>
            $"Minted(expires={Sealed.ExpiresAt:O}, sealedLength={Sealed.Ciphertext.Length})";
    }

    /// <summary>
    /// No token is needed: the run carries no resolvable repository binding, so there is nothing to scope a
    /// token to. Not a failure — the claim proceeds without a GitHub credential.
    /// </summary>
    public sealed record NotRequired : GitHubCredentialOutcome;

    /// <summary>
    /// The mint failed, so the claim must be refused and the run left claimable. A missing configuration, an
    /// unparseable repository URL, and a GitHub refusal all land here; none may degrade into a run with no
    /// credential.
    /// </summary>
    public sealed record Failed(string Detail) : GitHubCredentialOutcome;

    /// <summary>
    /// The token was withdrawn. <paramref name="GitHubStillAcceptedIt"/> is false when GitHub answered that
    /// the token was already invalid, so a caller can decide whether a <c>CredentialRevoked</c> event is
    /// honest.
    /// </summary>
    public sealed record Revoked(bool GitHubStillAcceptedIt) : GitHubCredentialOutcome;

    /// <summary>
    /// Nothing was held for this run, so there was nothing to withdraw — the desired end state, reported
    /// separately from a real revoke for the same reason the LLM revoke counts withdraws.
    /// </summary>
    public sealed record NothingToRevoke : GitHubCredentialOutcome;

    /// <summary>The revoke could not be completed and must be retried; the token may still be live.</summary>
    public sealed record RevokeFailed(string Detail) : GitHubCredentialOutcome;

    /// <summary>
    /// The sealed envelope cannot be opened — a rotated or lost key, or a tampered row. Nobody can revoke the
    /// token, so it lapses at its own expiry; the caller clears the column and records the fact rather than
    /// retrying a revoke that can never succeed. ADR-0039.
    /// </summary>
    public sealed record Unrecoverable(string Detail) : GitHubCredentialOutcome;
}
