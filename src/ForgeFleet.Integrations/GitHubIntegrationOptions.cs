namespace ForgeFleet.Integrations;

/// <summary>
/// The deployment configuration a process needs to mint a GitHub App installation token as a library
/// rather than through the one-shot CLI: the App identity, the guard that keeps the key off the agent
/// filesystem, and the key that seals a minted token before the Control Plane persists it.
/// </summary>
/// <remarks>
/// This bundles rather than duplicates. <see cref="App"/> is the same <see cref="GitHubAppOptions"/> the
/// CLI binds, so there is one definition of the App identity and one validation of it; the sealing key and
/// the forbidden roots are the two facts a long-running host needs and the CLI does not.
/// <para>
/// <see cref="Validate"/> is called at startup, so a Control Plane configured to mint but missing a
/// coordinate refuses to start instead of failing its first claim. That is the SPEC §19 rule the LLM
/// Gateway already follows.
/// </para>
/// </remarks>
public sealed class GitHubIntegrationOptions
{
    /// <summary>The configuration section a host binds; the same section the CLI binds its App block from.</summary>
    public const string SectionName = "Integrations:GitHub";

    /// <summary>
    /// Whether this process mints installation tokens. False by default, so a host without App
    /// credentials still starts and a claim simply carries no installation token; true makes every
    /// coordinate below required.
    /// </summary>
    public bool Enabled { get; set; }

    /// <summary>The App identity. The same object the one-shot CLI binds, so the two cannot drift.</summary>
    public GitHubAppOptions App { get; set; } = new();

    /// <summary>
    /// The roots a private key must not live under — the repository checkout and any workspace root. Both
    /// this host and the CLI hand them to the same <see cref="PrivateKeyGuard"/>.
    /// </summary>
    public IReadOnlyCollection<string> ForbiddenKeyRoots { get; set; } = [];

    /// <summary>
    /// The base64-encoded 32-byte AES-256-GCM key that seals an installation token before it is persisted.
    /// It never lives in the database: the Control Plane stores only ciphertext, so a database reader, a
    /// backup, or a replica cannot recover a usable token. ADR-0039.
    /// </summary>
    public string? TokenSealingKey { get; set; }

    /// <summary>
    /// The reasons this configuration cannot start, empty when it can. Called once at startup, so a value
    /// that would fail the first claim fails host construction instead. SPEC §19.
    /// </summary>
    public IReadOnlyList<string> Validate()
    {
        if (!Enabled)
        {
            return [];
        }

        var problems = new List<string>();

        if (string.IsNullOrWhiteSpace(App.AppId))
        {
            problems.Add(Required(nameof(GitHubAppOptions.AppId)));
        }

        if (string.IsNullOrWhiteSpace(App.InstallationId) || !App.InstallationId.All(char.IsAsciiDigit))
        {
            problems.Add($"{SectionName}:App:InstallationId must be a numeric installation id when {SectionName}:Enabled is true.");
        }

        if (string.IsNullOrWhiteSpace(App.PrivateKeyPath))
        {
            problems.Add(Required(nameof(GitHubAppOptions.PrivateKeyPath)));
        }

        if (!Uri.TryCreate(App.ApiBaseUrl, UriKind.Absolute, out _))
        {
            problems.Add($"{SectionName}:App:ApiBaseUrl must be an absolute URI when {SectionName}:Enabled is true.");
        }

        if (ReadSealingKey(TokenSealingKey) is not { } key)
        {
            problems.Add(
                $"{SectionName}:TokenSealingKey must be a base64-encoded 32-byte key when {SectionName}:Enabled is true.");
        }
        else
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(key);
        }

        return problems;
    }

    /// <summary>
    /// The primary sealing key as bytes, or <see langword="null"/> when the configured value is missing or
    /// the wrong length. Exactly 32 bytes because it is an AES-256 key; a mistyped one fails here at
    /// startup rather than at the first claim.
    /// </summary>
    public static byte[]? ReadSealingKey(string? base64Key)
    {
        if (string.IsNullOrWhiteSpace(base64Key))
        {
            return null;
        }

        byte[] key;
        try
        {
            key = Convert.FromBase64String(base64Key);
        }
        catch (FormatException)
        {
            return null;
        }

        return key.Length == 32 ? key : null;
    }

    private static string Required(string property) =>
        $"{SectionName}:App:{property} is required when {SectionName}:Enabled is true.";
}
