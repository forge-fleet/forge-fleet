using ForgeFleet.Integrations;

namespace ForgeFleet.Integrations.Tests;

/// <summary>
/// The command used to be static methods inside <c>Program.cs</c>, which meant its argument parsing
/// and its output could only be checked by eyeballing a run. These tests cover it as a service.
/// </summary>
public sealed class IssueTokenCommandTests
{
    private sealed class CapturedOutput
    {
        public StringWriter Out { get; } = new();

        public StringWriter Error { get; } = new();

        public CommandOutput ToOutput() => new(Out, Error);
    }

    /// <summary>
    /// The CLI reaches GitHub through the same broker the Control Plane resolves, so a test builds one around
    /// the service it configured. Revocation is not exercised here; this is the mint path. ADR-0039.
    /// </summary>
    private static GitHubTokenBroker Broker(GitHubAppTokenService service) =>
        new GitHubTokenBroker(service, new FakeTokenRevoker());

    private static (IssueTokenCommand Command, CapturedOutput Output, FakeInstallationTokenClient Client)
        CreateCommand()
    {
        var output = new CapturedOutput();
        var client = new FakeInstallationTokenClient();
        var options = TestHttp.Options();
        options.PrivateKeyPath = WriteKey();
        var service = new GitHubAppTokenService(
            new PrivateKeyGuard([]),
            client,
            options,
            new FixedClock());

        return (new IssueTokenCommand(Broker(service), output.ToOutput()), output, client);
    }

    [Fact]
    public async Task ParsingKeepsTheRepositoryNameAndDropsTheOwner()
    {
        // The owner selects nothing: the installation already determines it. Keeping it would imply
        // a scope that does not exist. SPEC §18.1.
        var request = IssueTokenCommand.Parse(["issue", "--repo", "forge-fleet/forge-fleet"]);

        Assert.Equal(["forge-fleet"], request.Repositories);
        Assert.Null(request.Permissions);
    }

    [Fact]
    public void ParsingReadsEveryRepositoryAndPermission()
    {
        var request = IssueTokenCommand.Parse(
        [
            "issue",
            "--repo", "owner/alpha",
            "--repo", "owner/beta",
            "--permission", "contents:write",
            "--permission", "issues:read",
        ]);

        Assert.Equal(["alpha", "beta"], request.Repositories);
        Assert.NotNull(request.Permissions);
        Assert.Equal(2, request.Permissions.Count);
    }

    [Theory]
    [InlineData("no-slash")]
    [InlineData("/name-without-owner")]
    public void AMalformedRepositoryIsAnArgumentError(string value)
    {
        // Nothing has been sent to GitHub at this point, so the fix is the command line, not a
        // retry.
        Assert.Throws<ArgumentException>(() => IssueTokenCommand.Parse(["issue", "--repo", value]));
    }

    [Fact]
    public void AMalformedPermissionIsAnArgumentError()
    {
        Assert.Throws<ArgumentException>(
            () => IssueTokenCommand.Parse(["issue", "--permission", "contents"]));
    }

    [Fact]
    public async Task AValidRunReportsTheScopeAndNeverTheToken()
    {
        var (command, output, client) = CreateCommand();

        var exitCode = await command.RunAsync(["issue", "--repo", "owner/alpha"], CancellationToken.None);

        Assert.Equal(IssueTokenCommand.Success, exitCode);
        Assert.Single(client.Calls);

        var printed = output.Out.ToString();
        Assert.Contains("issued:", printed, StringComparison.Ordinal);
        Assert.DoesNotContain("ghs_", printed, StringComparison.Ordinal);
        Assert.Empty(output.Error.ToString());
    }

    [Fact]
    public async Task MissingRepositoriesIsAnArgumentErrorAndNeverCallsGitHub()
    {
        var (command, output, client) = CreateCommand();

        // Note: no --repo. Reporting this as a credential failure would send the reader to the
        // wrong place; it is a typo in the command line.
        var exitCode = await command.RunAsync(["issue"], CancellationToken.None);

        Assert.Equal(IssueTokenCommand.InvalidArguments, exitCode);
        Assert.Empty(client.Calls);
        Assert.Contains("--repo", output.Error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AKeyFailureIsReportedAsAnExitCodeRatherThanAnException()
    {
        var output = new CapturedOutput();
        var options = TestHttp.Options();
        options.PrivateKeyPath = null;
        var service = new GitHubAppTokenService(
            new PrivateKeyGuard([]),
            new FakeInstallationTokenClient(),
            options,
            new FixedClock());
        var command = new IssueTokenCommand(Broker(service), output.ToOutput());

        var exitCode = await command.RunAsync(
            ["issue", "--repo", "owner/alpha"],
            CancellationToken.None);

        Assert.Equal(IssueTokenCommand.KeyRejected, exitCode);
        Assert.Contains("refused", output.Error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AGitHubFailureIsReportedWithItsOwnExitCode()
    {
        var output = new CapturedOutput();
        var client = new FakeInstallationTokenClient { Refuse = true };
        var options = TestHttp.Options();
        options.PrivateKeyPath = WriteKey();
        var service = new GitHubAppTokenService(
            new PrivateKeyGuard([]),
            client,
            options,
            new FixedClock());
        var command = new IssueTokenCommand(Broker(service), output.ToOutput());

        var exitCode = await command.RunAsync(
            ["issue", "--repo", "owner/alpha"],
            CancellationToken.None);

        Assert.Equal(IssueTokenCommand.IntegrationFailed, exitCode);
        Assert.Contains("failed", output.Error.ToString(), StringComparison.Ordinal);
    }

    /// <summary>
    /// A key the guard will accept: File.WriteAllText creates 0644, which the guard rightly refuses
    /// as readable by other users.
    /// </summary>
    private static string WriteKey()
    {
        var directory = Directory.CreateTempSubdirectory("forgefleet-cmd-");
        var path = Path.Combine(directory.FullName, "app.pem");
        File.WriteAllText(path, TestAppKey.CreatePem());

        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        return path;
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
    }
}
