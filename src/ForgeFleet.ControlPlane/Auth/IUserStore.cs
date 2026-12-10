namespace ForgeFleet.ControlPlane.Auth;

/// <summary>
/// The console user boundary, over ASP.NET Core Identity. A user is a row in the same PostgreSQL database the login
/// endpoint reads, so a user created on one instance signs in on another and survives a restart (AGENTS rule 4).
/// The interface returns <see cref="User"/> without its password hash reaching a caller's attention; hashing and
/// password verification are Identity's. SPEC §9.1, ADR-0003, ADR-0047.
/// </summary>
public interface IUserStore
{
    /// <summary>
    /// The user matching <paramref name="username"/> and <paramref name="password"/>, or <see langword="null"/>.
    /// The one call a sign-in makes, and the same answer for an unknown user as for a wrong password.
    /// </summary>
    Task<User?> AuthenticateAsync(string username, string password, CancellationToken cancellationToken);

    /// <summary>Every user, in creation order.</summary>
    Task<IReadOnlyList<User>> ListAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Creates a user through <c>UserManager</c> with <paramref name="password"/> hashed, or throws when Identity
    /// refuses the username or password.
    /// </summary>
    Task<User> CreateAsync(NewUser user, CancellationToken cancellationToken);

    /// <summary>Deletes the user, returning <see langword="false"/> when no row has that username.</summary>
    Task<bool> DeleteAsync(string username, CancellationToken cancellationToken);

    /// <summary>
    /// Creates the user when it is absent, and otherwise updates its claims without touching its password. This is the
    /// idempotent bootstrap the local stack runs on every start, so a restart does not rotate a credential.
    /// </summary>
    Task<User> EnsureAsync(NewUser user, CancellationToken cancellationToken);
}
