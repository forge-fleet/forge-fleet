using System.Net;
using System.Text.Json;

namespace ForgeFleet.Integrations.Tests;

/// <summary>
/// Gate 2 of M0: a short-lived installation token with only the required permissions, issued
/// from an App key kept outside the repository. The tests use a handler that stands in for
/// GitHub, so they prove the request Forge Fleet makes — least-privilege permissions, named
/// repositories, an App JWT and never the App key — and not that GitHub accepts it. A real
/// smoke test is described in [docs/m0-poc.md](../../../docs/m0-poc.md).
/// </summary>
public sealed class GitHubInstallationTokenTests
{
    [Fact]
    public async Task TheRequestNamesTheRepositoriesAndOnlyTheAttemptPermissions()
    {
        var handler = new FakeGitHubHandler();
        var client = TestHttp.Client(handler);

        await client.CreateInstallationTokenAsync(
            "app-jwt",
            ["forgefleet-demo"],
            GitHubPermission.AttemptDefaults,
            CancellationToken.None);

        using var body = JsonDocument.Parse(Assert.Single(handler.RequestBodies));
        Assert.Equal("forgefleet-demo", body.RootElement.GetProperty("repositories")[0].GetString());

        var permissions = body.RootElement.GetProperty("permissions");
        Assert.Equal("write", permissions.GetProperty("contents").GetString());
        Assert.Equal("write", permissions.GetProperty("pull_requests").GetString());
        Assert.Equal("read", permissions.GetProperty("metadata").GetString());

        // Nothing administrative is requested; least privilege is the default, not a caller choice.
        Assert.False(permissions.TryGetProperty("administration", out _));
        Assert.False(permissions.TryGetProperty("actions", out _));
    }

    [Fact]
    public async Task TheAppJwtIsSentAndTheInstallationTokenIsReturned()
    {
        var handler = new FakeGitHubHandler();
        var client = TestHttp.Client(handler);

        var token = await client.CreateInstallationTokenAsync(
            "app-jwt-value",
            ["forgefleet-demo"],
            GitHubPermission.AttemptDefaults,
            CancellationToken.None);

        Assert.Equal("ghs_fake_installation_token", token.Token);
        Assert.Equal("Bearer", handler.Requests[0].Headers.Authorization!.Scheme);
        Assert.Equal("app-jwt-value", handler.Requests[0].Headers.Authorization!.Parameter);

        var target = handler.Requests[0].RequestUri!.AbsoluteUri;
        Assert.Equal("https://api.github.test/app/installations/7890/access_tokens", target);
    }

    [Theory]
    [InlineData("../orgs/acme")]
    [InlineData("7890/../../orgs/acme")]
    [InlineData("7890?x=1")]
    [InlineData("7890#fragment")]
    [InlineData("abc")]
    [InlineData("")]
    public async Task AnInstallationIdThatCouldEscapeTheEndpoint_IsRefusedBeforeAnyRequest(
        string installationId)
    {
        // URI resolution would otherwise climb out of the fixed path: with "../orgs/acme" the
        // request becomes /orgs/acme/access_tokens, a route this client was never audited for.
        var handler = new FakeGitHubHandler();
        var client = TestHttp.Client(handler, TestHttp.Options(installationId: installationId));

        var error = await Assert.ThrowsAsync<GitHubIntegrationException>(() =>
            client.CreateInstallationTokenAsync(
                "app-jwt",
                ["forgefleet-demo"],
                GitHubPermission.AttemptDefaults,
                CancellationToken.None));

        Assert.Contains("installation id", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData("administration", "write")]
    [InlineData("contents", "admin")]
    [InlineData("secrets", "write")]
    public async Task APermissionOutsideTheAllowlist_IsRefusedBeforeAnyRequest(
        string name,
        string level)
    {
        // SPEC §17 SEC-05: a broad permission is an explicit refusal, not a silent downgrade.
        var handler = new FakeGitHubHandler();
        var client = TestHttp.Client(handler);

        var error = await Assert.ThrowsAsync<GitHubIntegrationException>(() =>
            client.CreateInstallationTokenAsync(
                "app-jwt",
                ["forgefleet-demo"],
                [new GitHubPermission { Name = name, Level = level }],
                CancellationToken.None));

        Assert.Contains("allowlist", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task AnEmptyRepositoryList_IsRefusedSoTheTokenCannotCoverTheInstallation()
    {
        var handler = new FakeGitHubHandler();
        var client = TestHttp.Client(handler);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            client.CreateInstallationTokenAsync(
                "app-jwt",
                [],
                GitHubPermission.AttemptDefaults,
                CancellationToken.None));

        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task ARefusedTokenRequest_ReportsTheStatusButNotTheBody()
    {
        // The body can echo request metadata; the status is enough to act on.
        var handler = new FakeGitHubHandler { StatusCode = HttpStatusCode.Forbidden };
        var client = TestHttp.Client(handler);

        var error = await Assert.ThrowsAsync<GitHubIntegrationException>(() =>
            client.CreateInstallationTokenAsync(
                "app-jwt",
                ["forgefleet-demo"],
                GitHubPermission.AttemptDefaults,
                CancellationToken.None));

        Assert.Contains("403", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Resource not accessible", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheTokenService_ReadsTheKeyFromDiskAndNeverPutsItOnTheWire()
    {
        var pem = TestAppKey.CreatePem();
        using var key = new TemporaryPrivateKey(pem);
        var handler = new FakeGitHubHandler();
        var options = TestHttp.Options();
        options.PrivateKeyPath = key.Path;

        var service = new GitHubAppTokenService(
            new PrivateKeyGuard([]),
            TestHttp.Client(handler, options),
            options,
            new FixedClock());

        var token = await service.IssueAsync(["forgefleet-demo"], null, CancellationToken.None);

        Assert.Equal("ghs_fake_installation_token", token.Token);

        // The wire carries a signed JWT; the raw PEM never appears in it.
        var sent = handler.Requests[0].Headers.Authorization!.Parameter!;
        Assert.Equal(3, sent.Split('.').Length);
        Assert.DoesNotContain("PRIVATE KEY", sent, StringComparison.Ordinal);
        Assert.NotEqual(pem.Trim(), sent);
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() =>
            new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
    }
}
