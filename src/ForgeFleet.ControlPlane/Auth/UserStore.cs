using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace ForgeFleet.ControlPlane.Auth;

/// <summary>
/// Console users over ASP.NET Core Identity's <see cref="UserManager{TUser}"/>. Identity owns what this repository
/// would otherwise get wrong: the password hash and its format, the unique normalized username, and the password
/// policy. A sign-in is a username lookup plus <c>CheckPasswordAsync</c>, which is the standard password check rather
/// than a hand-rolled comparison. SPEC §9.1, ADR-0047.
/// </summary>
public sealed class UserStore(UserManager<User> users) : IUserStore
{
    public async Task<User?> AuthenticateAsync(string username, string password, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(username);
        ArgumentNullException.ThrowIfNull(password);

        cancellationToken.ThrowIfCancellationRequested();

        // An unknown user and a wrong password are one answer: the endpoint answers 401 for both, so a lookup cannot
        // say which half was wrong. ADR-0003.
        var user = await users.FindByNameAsync(username).ConfigureAwait(false);
        return user is not null && await users.CheckPasswordAsync(user, password).ConfigureAwait(false)
            ? user
            : null;
    }

    public async Task<IReadOnlyList<User>> ListAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // The store is small (the operators of one deployment) and the command prints all of it, so the collection is
        // materialized whole. The order is applied after the read: an ordinal comparer on Id has no SQL translation,
        // and creation order is the whole point of the sort.
        var all = await users.Users.ToListAsync(cancellationToken).ConfigureAwait(false);
        return [.. all.OrderBy(user => user.CreatedAt).ThenBy(user => user.Id, StringComparer.Ordinal)];
    }

    public async Task<User> CreateAsync(NewUser user, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);

        var entity = new User
        {
            UserName = user.Username,
            ActorId = user.ActorId,
            ProjectId = user.ProjectId,
            Capabilities = [.. user.Capabilities],
            CreatedAt = user.CreatedAt,
        };

        // Identity hashes the password and enforces the unique normalized username. A failure is a refusal the
        // command prints, never a row without a usable credential.
        var result = await users.CreateAsync(entity, user.Password).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            throw new InvalidOperationException(
                $"Creating user '{user.Username}' failed: {string.Join(" ", result.Errors.Select(error => error.Description))}");
        }

        return entity;
    }

    public async Task<bool> DeleteAsync(string username, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(username);

        cancellationToken.ThrowIfCancellationRequested();

        var user = await users.FindByNameAsync(username).ConfigureAwait(false);
        if (user is null)
        {
            return false;
        }

        var result = await users.DeleteAsync(user).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            throw new InvalidOperationException(
                $"Deleting user '{username}' failed: {string.Join(" ", result.Errors.Select(error => error.Description))}");
        }

        return true;
    }

    public async Task ResetPasswordAsync(User user, string password, CancellationToken cancellationToken)
    {
        // Only reached by the stack's first-run rotation; the method is part of the store so the hash stays Identity's.
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(password);

        cancellationToken.ThrowIfCancellationRequested();

        // Identity hashes the new password; the old hash is replaced in place. A failure is a refusal, never a row with
        // two credentials.
        var result = await users.AddPasswordAsync(user, password).ConfigureAwait(false);
        if (result.Succeeded)
        {
            return;
        }

        // AddPasswordAsync refuses when the user already has one, which is the ordinary case here: remove and re-add.
        var removed = await users.RemovePasswordAsync(user).ConfigureAwait(false);
        if (!removed.Succeeded)
        {
            throw new InvalidOperationException(
                $"Clearing the password for '{user.UserName}' failed: {string.Join(" ", removed.Errors.Select(error => error.Description))}");
        }

        var added = await users.AddPasswordAsync(user, password).ConfigureAwait(false);
        if (!added.Succeeded)
        {
            throw new InvalidOperationException(
                $"Setting the password for '{user.UserName}' failed: {string.Join(" ", added.Errors.Select(error => error.Description))}");
        }
    }

    public async Task<User> EnsureAsync(NewUser user, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);

        cancellationToken.ThrowIfCancellationRequested();

        var existing = await users.FindByNameAsync(user.Username).ConfigureAwait(false);
        if (existing is null)
        {
            return await CreateAsync(user, cancellationToken).ConfigureAwait(false);
        }

        // The bootstrap refreshes the claims and never the password: a stack restart must not rotate the operator's
        // credential out from under whoever is signed in. ADR-0047.
        existing.ActorId = user.ActorId;
        existing.ProjectId = user.ProjectId;
        existing.Capabilities = [.. user.Capabilities];
        var result = await users.UpdateAsync(existing).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            throw new InvalidOperationException(
                $"Updating user '{user.Username}' failed: {string.Join(" ", result.Errors.Select(error => error.Description))}");
        }

        return existing;
    }
}
