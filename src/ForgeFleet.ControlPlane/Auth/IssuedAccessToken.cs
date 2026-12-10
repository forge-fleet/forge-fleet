namespace ForgeFleet.ControlPlane.Auth;

/// <summary>
/// A token minted for a configured operator. <see cref="ExpiresAt"/> is the instant the bearer validation
/// pipeline will refuse it, so the console can return to sign-in without guessing. ADR-0003.
/// </summary>
public sealed record IssuedAccessToken(string Token, DateTimeOffset ExpiresAt);
