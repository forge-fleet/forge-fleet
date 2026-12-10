namespace ForgeFleet.ControlPlane.Auth;

/// <summary>
/// A console user ready to be created. The password is the plaintext the <c>users</c> command generated or accepted;
/// <c>UserManager.CreateAsync</c> hashes it before the row is written, so nothing downstream of the store sees it.
/// ADR-0047.
/// </summary>
public sealed record NewUser
{
    public required string Username { get; init; }
    public required string Password { get; init; }
    public required string ActorId { get; init; }
    public required long ProjectId { get; init; }
    public required IReadOnlyList<string> Capabilities { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
}
