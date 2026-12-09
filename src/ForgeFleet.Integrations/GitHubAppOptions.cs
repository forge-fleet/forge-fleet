namespace ForgeFleet.Integrations;

/// <summary>
/// The GitHub App identity. The App id and installation are not secret; the private key that
/// signs installation requests is, and never lives in this object — only its location does.
/// SPEC §17 SEC-05, §18.1.
/// </summary>
public sealed class GitHubAppOptions
{
    /// <summary>
    /// The section the App identity is nested under: <c>Integrations:GitHub</c> binds
    /// <see cref="GitHubIntegrationOptions"/>, whose <see cref="GitHubIntegrationOptions.App"/> is this type. The
    /// App's own keys therefore sit at <c>Integrations:GitHub:App:…</c>, not directly under this section. ADR-0039.
    /// </summary>
    public const string SectionName = "Integrations:GitHub";

    public string? AppId { get; set; }

    public string? InstallationId { get; set; }

    /// <summary>Absolute path to the PEM private key. Must resolve outside the repository and any workspace.</summary>
    public string? PrivateKeyPath { get; set; }

    /// <summary>GitHub REST root. Fixed here so a request cannot choose a different host.</summary>
    public string ApiBaseUrl { get; set; } = "https://api.github.com";

    /// <summary>
    /// Lifetime requested for the App JWT. GitHub rejects more than 10 minutes; the spec-recommended
    /// value is well inside that, and the installation token itself lasts one hour regardless.
    /// SPEC §18.1.
    /// </summary>
    public int AppJwtLifetimeSeconds { get; set; } = 540;

    /// <summary>Clock skew allowed on the <c>iat</c> claim, because the signer's clock may drift.</summary>
    public int AppJwtClockSkewSeconds { get; set; } = 60;

    /// <summary>Lifetime asked of GitHub for the installation token. GitHub caps this at one hour.</summary>
    public int InstallationTokenLifetimeMinutes { get; set; } = 60;
}
