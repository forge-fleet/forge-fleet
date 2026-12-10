using Microsoft.AspNetCore.Identity;

namespace ForgeFleet.ControlPlane.Auth;

/// <summary>
/// A console operator. It is an ASP.NET Core Identity <see cref="IdentityUser"/>, so <c>UserManager</c> creates it,
/// hashes its password with <c>PasswordHasher</c>, and enforces the unique username through Identity's normalized
/// index — none of which this repository implements itself. <see cref="ActorId"/> and <see cref="ProjectId"/> are the
/// token claims the endpoints prove ownership of; the password never appears here because Identity owns it.
/// SPEC §9.1, ADR-0030, ADR-0047.
/// </summary>
public sealed class User : IdentityUser
{
    /// <summary>The actor a minted token names as its subject. It is the project's owner (ADR-0030).</summary>
    public string ActorId { get; set; } = string.Empty;

    /// <summary>The project a minted token names. It remains a request the endpoints prove ownership of.</summary>
    public long ProjectId { get; set; }

    /// <summary>The capability claims a minted token carries, in the closed vocabulary of ADR-0031.</summary>
    public string[] Capabilities { get; set; } = [];

    public DateTimeOffset CreatedAt { get; set; }
}
