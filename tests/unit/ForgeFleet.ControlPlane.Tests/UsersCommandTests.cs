using ForgeFleet.ControlPlane.Auth;

namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// The <c>users</c> command's argument surface, which is where a typo can grant more authority than the operator
/// asked for. The store and the database are exercised elsewhere; this pins the parser and the ownership rule.
/// ADR-0047.
/// </summary>
/// <remarks>
/// The tests in one class run sequentially, but a reset in one test must not land between another test's command and
/// its assertion, so each test seeds what it needs and the class resets once, up front.
/// </remarks>
[Collection(ConsoleAuthCollection.Name)]
public sealed class UsersCommandTests(PostgresFixture fixture) : IAsyncLifetime
{
    public async Task InitializeAsync() => await fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    private static string[] Args(params string[] words) => ["users", .. words];

    private async Task<(int Exit, string Out, string Error)> RunAsync(params string[] args)
    {
        var outWriter = new StringWriter();
        var errorWriter = new StringWriter();
        var previousOut = Console.Out;
        var previousError = Console.Error;
        Console.SetOut(outWriter);
        Console.SetError(errorWriter);
        try
        {
            using var factory = new ControlPlaneFactory(
                fixture.ConnectionString,
                extraSettings: new Dictionary<string, string?>
                {
                    ["ControlPlane:Auth:Enabled"] = "true",
                    ["ControlPlane:Auth:Bootstrap:Username"] = string.Empty,
                    ["Authentication:Schemes:Bearer:SigningKeys:0:Issuer"] = "test",
                    ["Authentication:Schemes:Bearer:SigningKeys:0:Value"] =
                        Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("a-development-signing-key-32-bytes")),
                });
            // A browser client boots the host, which is what builds the container the command resolves its store from.
            using var client = factory.CreateClient();
            var exit = await UsersCommand.RunAsync(args, factory.Services);
            return (exit, outWriter.ToString(), errorWriter.ToString());
        }
        finally
        {
            Console.SetOut(previousOut);
            Console.SetError(previousError);
        }
    }

    [Fact]
    public async Task A_capability_outside_the_vocabulary_is_refused_rather_than_dropped()
    {
        // `--capability` takes the closed vocabulary of ADR-0031. A name that is not in it must be an error, not a
        // silently ignored value: a dropped `kill` would leave the operator believing the user can act when it cannot,
        // and a dropped typo would fall back to the default set, which grants more. Refused before the store is used.
        var (exit, _, error) = await RunAsync(
            Args("create", "--username", "alice", "--capability", "teleport"));

        Assert.NotEqual(0, exit);
        Assert.Contains("teleport", error, StringComparison.Ordinal);
        Assert.Contains("Known", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_option_that_does_not_exist_is_refused_rather_than_ignored()
    {
        // An unknown option used to be skipped, so a misspelt flag fell through to the default capabilities, which
        // include kill and finalize. A typo that grants more authority than asked is the failure this pins; the flag
        // below is deliberately not a real option.
        var (exit, _, error) = await RunAsync(
            Args("create", "--username", "alice", "--unknown-flag", "steer"));

        Assert.NotEqual(0, exit);
        Assert.Contains("--unknown-flag", error, StringComparison.Ordinal);
        Assert.Contains("Known options", error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("0")]
    [InlineData("-1")]
    public async Task A_project_id_that_is_not_a_positive_integer_is_refused(string value)
    {
        var (exit, _, error) = await RunAsync(
            Args("create", "--username", "alice", "--project-id", value));

        Assert.NotEqual(0, exit);
        Assert.Contains("positive integer", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_option_without_a_value_is_refused()
    {
        var (exit, _, error) = await RunAsync(Args("create", "--username"));

        Assert.NotEqual(0, exit);
        Assert.Contains("needs a value", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_user_cannot_be_created_for_a_project_its_actor_does_not_own()
    {
        // The runtime proves ownership on every project-scoped call, so a row whose pair fails that check is either a
        // credential that cannot act or one that impersonates another actor's ownership. Creating it is refused with
        // the same predicate the runtime uses. ADR-0030, ADR-0047.
        long project;
        await using (var db = await fixture.CreateDbContextAsync())
        {
            project = await TestProjects.SeedAsync(db);
        }

        var (exit, _, error) = await RunAsync(
            Args("create", "--username", "attacker", "--password", "a-real-test-password",
                 "--actor-id", "someone-else", "--project-id", project.ToString(System.Globalization.CultureInfo.InvariantCulture)));

        Assert.NotEqual(0, exit);
        Assert.Contains("not owned by actor", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_password_file_is_read_instead_of_a_password_on_the_command_line()
    {
        // /proc<pid>/cmdline is readable by another local user; a 0600 file is not. The flag exists so the stack can pass
        // the path and never the secret. ADR-0047.
        long project;
        await using (var db = await fixture.CreateDbContextAsync())
        {
            project = await TestProjects.SeedAsync(db);
        }

        var passwordFile = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(passwordFile, "a-file-test-password\n");

            var created = await RunAsync(
                Args("create", "--username", "alice", "--password-file", passwordFile,
                     "--actor-id", TestProjects.OwnerId,
                     "--project-id", project.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            Assert.Equal(0, created.Exit);

            // The point of the flag is argv, not stdout: the password is printed once, as for a generated one, but it was
            // never an argument another local user could read. The value in the file is what the user can sign in with.
            var store = await TestUsers.CreateStoreAsync(fixture);
            Assert.NotNull(await store.AuthenticateAsync("alice", "a-file-test-password", CancellationToken.None));
        }
        finally
        {
            File.Delete(passwordFile);
        }
    }

    [Fact]
    public async Task A_user_owned_by_the_project_owner_is_created_and_listed()
    {
        long project;
        await using (var db = await fixture.CreateDbContextAsync())
        {
            project = await TestProjects.SeedAsync(db);
        }

        var created = await RunAsync(
            Args("create", "--username", "alice", "--password", "a-real-test-password",
                 "--actor-id", TestProjects.OwnerId, "--project-id", project.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        Assert.Equal(0, created.Exit);

        var (exit, output, _) = await RunAsync(Args("list"));
        Assert.Equal(0, exit);
        Assert.Contains("alice", output, StringComparison.Ordinal);
        Assert.Contains("USERNAME", output, StringComparison.Ordinal);
    }
}
