namespace ForgeFleet.ControlPlane.Auth;

/// <summary>
/// The configured console sign-in. A credential names the actor and project a token is minted for, so the
/// endpoint never invents either from the request body. Disabled by default and unavailable outside the
/// Development issuer, because production identity is still undecided. ADR-0003.
/// </summary>
public sealed class LoginOptions
{
    public const string SectionName = "ControlPlane:Auth";

    /// <summary>
    /// Whether <c>POST /v1/auth/login</c> may mint a token. Off by default: an install that has not named
    /// credentials must not accept a guess.
    /// </summary>
    public bool Enabled { get; init; }

    /// <summary>How long a minted token is valid. Positive when <see cref="Enabled"/> is set.</summary>
    public TimeSpan Lifetime { get; init; } = TimeSpan.FromHours(1);

    /// <summary>
    /// The audience written into a minted token. It matches the audience the local Development tokens use
    /// and is read by the same bearer validation pipeline (ADR-0003).
    /// </summary>
    public string Audience { get; init; } = "forgefleet-control-plane";

    /// <summary>The configured operators. Empty means login cannot be enabled.</summary>
    public IReadOnlyList<LoginCredential> Credentials { get; init; } = [];
}
