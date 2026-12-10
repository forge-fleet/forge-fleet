using ForgeFleet.ControlPlane.Auth;
using ForgeFleet.ControlPlane.Persistence;

namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// The console user store over ASP.NET Core Identity against real PostgreSQL: a created user authenticates, the row's
/// password is Identity's hash rather than plaintext, a wrong password and an unknown user are the same answer, the
/// username is unique, and the bootstrap seed never rotates a password. Those are the properties sign-in depends on.
/// ADR-0003, ADR-0047.
/// </summary>
[Collection(ConsoleAuthCollection.Name)]
public sealed class UserStoreTests(PostgresFixture fixture) : IAsyncLifetime
{
    private long _projectId;

    public async Task InitializeAsync()
    {
        await fixture.ResetAsync();
        await using var db = await fixture.CreateDbContextAsync();
        _projectId = await TestProjects.SeedAsync(db);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private static NewUser NewUser(string username, string password = "a-real-test-password", long projectId = 1) =>
        new()
        {
            Username = username,
            Password = password,
            ActorId = $"{username}-actor",
            ProjectId = projectId,
            Capabilities = ["steer", "tasks"],
            CreatedAt = DateTimeOffset.UtcNow,
        };

    private Task<UserStore> StoreAsync() => TestUsers.CreateStoreAsync(fixture);

    [Fact]
    public async Task A_created_user_authenticates_and_the_row_holds_an_identity_hash()
    {
        var store = await StoreAsync();
        await store.CreateAsync(NewUser("alice", projectId: _projectId), CancellationToken.None);

        var authenticated = await store.AuthenticateAsync("alice", "a-real-test-password", CancellationToken.None);
        Assert.NotNull(authenticated);
        Assert.Equal(_projectId, authenticated.ProjectId);
        Assert.Equal(["steer", "tasks"], authenticated.Capabilities);

        await using var db = await fixture.CreateDbContextAsync();
        var row = db.Users.Single();
        Assert.NotNull(row.PasswordHash);
        Assert.DoesNotContain("a-real-test-password", row.PasswordHash, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("alice", "wrong-test-password")]
    [InlineData("nobody", "a-real-test-password")]
    public async Task A_wrong_password_and_an_unknown_user_are_both_refused(string username, string password)
    {
        var store = await StoreAsync();
        await store.CreateAsync(NewUser("alice", projectId: _projectId), CancellationToken.None);

        Assert.Null(await store.AuthenticateAsync(username, password, CancellationToken.None));
    }

    [Fact]
    public async Task The_username_is_unique()
    {
        var store = await StoreAsync();
        await store.CreateAsync(NewUser("alice", projectId: _projectId), CancellationToken.None);

        // Identity's normalized-username index is the guarantee, so the second create is refused rather than
        // producing a second operator with the same name.
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => store.CreateAsync(NewUser("alice", projectId: _projectId), CancellationToken.None));
    }

    [Fact]
    public async Task Ensure_updates_the_claims_but_never_the_password()
    {
        var store = await StoreAsync();
        await store.CreateAsync(NewUser("alice", projectId: _projectId), CancellationToken.None);

        // The stack re-runs its bootstrap on every start; a restart must not rotate a credential out from under
        // whoever is signed in. ADR-0047.
        await store.EnsureAsync(
            NewUser("alice", password: "a-different-test-password", projectId: _projectId) with { Capabilities = ["steer"] },
            CancellationToken.None);

        Assert.NotNull(await store.AuthenticateAsync("alice", "a-real-test-password", CancellationToken.None));
        Assert.Null(await store.AuthenticateAsync("alice", "a-different-test-password", CancellationToken.None));
        Assert.Equal(["steer"], (await store.ListAsync(CancellationToken.None)).Single().Capabilities);
    }

    [Fact]
    public async Task ResetPassword_changes_the_password_an_existing_user_accepts()
    {
        // The stack generates a password file and a user independently; when the file is regenerated over an existing
        // volume, this is what makes the printed password real again. ADR-0048.
        var store = await StoreAsync();
        var created = await store.CreateAsync(NewUser("alice", projectId: _projectId), CancellationToken.None);

        await store.ResetPasswordAsync(created, "a-rotated-test-password", CancellationToken.None);

        Assert.NotNull(await store.AuthenticateAsync("alice", "a-rotated-test-password", CancellationToken.None));
        Assert.Null(await store.AuthenticateAsync("alice", "a-real-test-password", CancellationToken.None));
    }

    [Fact]
    public async Task Sixteen_failures_lock_the_account_and_the_right_password_is_then_refused()
    {
        // CheckPasswordAsync alone counts nothing, so before this the Identity lockout columns were dead and a guess
        // could run forever. The store counts each failure and honours the lock; the HTTP limiter keeps a burst from
        // reaching sixteen inside one window, which is why this is asserted here rather than through the endpoint.
        // ADR-0047.
        var store = await StoreAsync();
        await store.CreateAsync(NewUser("alice", projectId: _projectId), CancellationToken.None);

        for (var attempt = 0; attempt < 16; attempt++)
        {
            Assert.Null(await store.AuthenticateAsync("alice", "wrong-test-password", CancellationToken.None));
        }

        Assert.Null(await store.AuthenticateAsync("alice", "a-real-test-password", CancellationToken.None));
    }

    [Fact]
    public async Task Delete_removes_the_user_and_is_false_for_an_unknown_name()
    {
        var store = await StoreAsync();
        await store.CreateAsync(NewUser("alice", projectId: _projectId), CancellationToken.None);

        Assert.True(await store.DeleteAsync("alice", CancellationToken.None));
        Assert.False(await store.DeleteAsync("alice", CancellationToken.None));
        Assert.Empty(await store.ListAsync(CancellationToken.None));
    }
}
