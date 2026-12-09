namespace ForgeFleet.Contracts.Lifecycle;

/// <summary>
/// What the Control Plane keeps about a run's GitHub App installation token: the token sealed under a key
/// the database does not hold, and the instant GitHub stops accepting it.
/// </summary>
/// <remarks>
/// The plaintext is deliberately absent, exactly as <see cref="AttemptCredentialMetadata"/> is for the LLM
/// credential, but the sealed value is present where that type keeps none: GitHub can revoke an installation
/// token only by being handed the token itself, so whoever can open this value is the only party able to
/// withdraw it before its hour is up. A reader of the table, a backup, or a replica therefore holds
/// ciphertext, not a credential. ADR-0039.
/// </remarks>
/// <param name="Ciphertext">The AES-GCM envelope; never the token itself.</param>
/// <param name="ExpiresAt">When GitHub stops accepting the token, whether or not it was revoked first.</param>
public sealed record GitHubInstallationCredential(string Ciphertext, DateTimeOffset ExpiresAt);
