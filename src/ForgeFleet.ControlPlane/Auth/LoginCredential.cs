namespace ForgeFleet.ControlPlane.Auth;

/// <summary>
/// One configured console operator. The password is compared with the submitted value; the actor and project
/// are claims placed in the minted token, never values the caller supplies. The project claim remains a
/// request: every project-scoped endpoint still proves ownership against the stored row. ADR-0030.
/// </summary>
public sealed class LoginCredential
{
    public string Username { get; init; } = string.Empty;

    public string Password { get; init; } = string.Empty;

    public string ActorId { get; init; } = string.Empty;

    public long ProjectId { get; init; }

    /// <summary>The capabilities the minted token carries. Empty means the token can authenticate but authorize nothing.</summary>
    public IReadOnlyList<string> Capabilities { get; init; } = [];
}
