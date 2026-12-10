namespace ForgeFleet.ControlPlane.Auth;

/// <summary>
/// The console sign-in's policy. The credentials themselves are rows in <c>control_plane.users</c>, not
/// configuration: a user is created and deleted at runtime by the <c>users</c> command, and two Control Plane
/// instances must read the same set. This type holds what an operator configures — whether sign-in is on, the token
/// lifetime, the audience, and whether the bootstrap credential from configuration is honoured.
/// DISABLED by default and unavailable outside the Development issuer, because production identity is still
/// undecided. ADR-0003, ADR-0047.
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


}
