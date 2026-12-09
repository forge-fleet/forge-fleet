using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace ForgeFleet.Integrations.Tests;

/// <summary>
/// The CLI and the Control Plane must reach the mint through one implementation, and the attempt's permissions are
/// the issue's fixed list rather than anything a caller supplies. SPEC §17 SEC-05, §18.1, ADR-0039.
/// </summary>
public sealed class GitHubTokenBrokerTests
{
    [Fact]
    public async Task The_broker_mints_one_repository_with_exactly_the_attempt_permissions()
    {
        var handler = new FakeGitHubHandler();
        var broker = Broker(handler);

        var repository = GitHubRepositoryReference.Parse("https://github.com/forge-fleet/forge-fleet");
        Assert.NotNull(repository);

        await broker.MintAttemptTokenAsync(repository, CancellationToken.None);

        using var body = System.Text.Json.JsonDocument.Parse(Assert.Single(handler.RequestBodies));
        Assert.Equal("forge-fleet", body.RootElement.GetProperty("repositories")[0].GetString());

        var permissions = body.RootElement.GetProperty("permissions");
        Assert.Equal("write", permissions.GetProperty("contents").GetString());
        Assert.Equal("write", permissions.GetProperty("pull_requests").GetString());
        Assert.Equal("read", permissions.GetProperty("checks").GetString());
        Assert.Equal("read", permissions.GetProperty("metadata").GetString());

        // Least privilege is the point: nothing the issue did not name is requested.
        Assert.Equal(4, permissions.EnumerateObject().Count());
        Assert.False(permissions.TryGetProperty("issues", out _));
        Assert.False(permissions.TryGetProperty("actions", out _));
        Assert.False(permissions.TryGetProperty("administration", out _));
    }

    [Fact]
    public void The_attempt_permissions_are_the_four_the_run_needs()
    {
        Assert.Equal(
            ["metadata:read", "contents:write", "pull_requests:write", "checks:read"],
            GitHubTokenBroker.AttemptPermissions.Select(p => $"{p.Name}:{p.Level}"));
    }

    [Fact]
    public async Task A_revoke_reaches_the_revoke_endpoint_with_the_token_being_revoked()
    {
        var handler = new FakeGitHubHandler();
        var broker = Broker(handler);

        var outcome = await broker.RevokeAsync("ghs_token_to_revoke", CancellationToken.None);

        Assert.IsType<InstallationTokenRevocation.Revoked>(outcome);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Delete, request.Method);
        Assert.Equal("https://api.github.test/installation/token", request.RequestUri!.AbsoluteUri);
        Assert.Equal("ghs_token_to_revoke", request.Headers.Authorization!.Parameter);
    }

    [Fact]
    public async Task A_revoke_of_a_token_GitHub_already_rejects_is_the_end_state()
    {
        var handler = new FakeGitHubHandler { RevokeStatusCode = System.Net.HttpStatusCode.Unauthorized };
        var broker = Broker(handler);

        var outcome = await broker.RevokeAsync("ghs_expired", CancellationToken.None);

        Assert.IsType<InstallationTokenRevocation.AlreadyInvalid>(outcome);
    }

    [Fact]
    public async Task A_revoke_that_cannot_be_delivered_reports_so_rather_than_claiming_success()
    {
        var handler = new FakeGitHubHandler { RevokeStatusCode = System.Net.HttpStatusCode.InternalServerError };
        var broker = Broker(handler);

        var outcome = await broker.RevokeAsync("ghs_live", CancellationToken.None);

        Assert.IsType<InstallationTokenRevocation.Unavailable>(outcome);
    }

    [Fact]
    public void The_one_shot_command_resolves_through_the_shared_registration()
    {
        // The CLI's Program calls AddGitHubIntegration and resolves IssueTokenCommand from that container. Building
        // the same container here proves the command is constructible from it — if Program went back to
        // GitHubAppTokenService, this registration would no longer satisfy the command's constructor and the
        // resolution would throw. ADR-0039.
        var configuration = Configuration();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton<CommandOutput>(new CommandOutput(TextWriter.Null, TextWriter.Null));
        services.AddGitHubIntegration(configuration);
        services.AddSingleton<IssueTokenCommand>();

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        Assert.NotNull(scope.ServiceProvider.GetRequiredService<IssueTokenCommand>());
        Assert.IsType<GitHubTokenBroker>(scope.ServiceProvider.GetRequiredService<IGitHubTokenBroker>());
    }

    [Fact]
    public void The_cli_and_the_control_plane_resolve_the_same_broker()
    {
        // Both hosts call this registration: the CLI in Program.cs, the Control Plane in its own. The test asserts
        // the container yields the broker rather than a second composition of the mint sequence. ADR-0039.
        var configuration = Configuration();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddGitHubIntegration(configuration);

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        Assert.IsType<GitHubTokenBroker>(scope.ServiceProvider.GetRequiredService<IGitHubTokenBroker>());
    }

    private static IConfiguration Configuration() =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Integrations:GitHub:Enabled"] = "false",
            })
            .Build();

    private static GitHubTokenBroker Broker(FakeGitHubHandler handler)
    {
        var options = TestHttp.Options();
        options.PrivateKeyPath = WriteKey();
        var service = new GitHubAppTokenService(
            new PrivateKeyGuard([]),
            TestHttp.Client(handler, options),
            options,
            TimeProvider.System);

        return new GitHubTokenBroker(service, new GitHubTokenRevokeClient(new HttpClient(handler), options));
    }

    /// <summary>
    /// A key the guard will accept: File.WriteAllText creates 0644, which the guard rightly refuses as readable by
    /// other users.
    /// </summary>
    private static string WriteKey()
    {
        var directory = Directory.CreateTempSubdirectory("forgefleet-broker-");
        var path = Path.Combine(directory.FullName, "app.pem");
        File.WriteAllText(path, TestAppKey.CreatePem());

        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        return path;
    }
}
