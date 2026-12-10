namespace ForgeFleet.ControlPlane.Auth;

/// <summary>
/// The one user a deployment may seed from configuration, so a fresh database has someone who can sign in and create
/// the rest through the <c>users</c> command. It is a seed, not the credential store: login reads the
/// <c>users</c> table, and this value is written into it once, on startup, when the table has no such user.
/// SPEC §9.1, ADR-0003, ADR-0047.
/// </summary>
public sealed class LoginBootstrapOptions
{
    public const string SectionName = "ControlPlane:Auth:Bootstrap";


    public string? Username { get; init; }
    public string? Password { get; init; }

    /// <summary>The actor a token names. Defaults to <see cref="Username"/> when blank.</summary>
    public string? ActorId { get; init; }

    /// <summary>The project a token names; the seeded user owns it. ADR-0030.</summary>
    public long ProjectId { get; init; }

    /// <summary>The capabilities the seeded token carries. Defaults to the console's default set.</summary>
    public IReadOnlyList<string> Capabilities { get; init; } = [];

    public DateTimeOffset CreatedAt { get; init; }
}
