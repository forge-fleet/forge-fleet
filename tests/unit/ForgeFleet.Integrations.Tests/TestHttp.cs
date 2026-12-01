using System.Net.Http.Headers;

namespace ForgeFleet.Integrations.Tests;

public static class TestHttp
{
    public static GitHubAppOptions Options(string appId = "123456", string installationId = "7890") => new()
    {
        AppId = appId,
        InstallationId = installationId,
        ApiBaseUrl = "https://api.github.test",
    };

    public static GitHubInstallationTokenClient Client(FakeGitHubHandler handler, GitHubAppOptions? options = null) =>
        new(new HttpClient(handler), options ?? Options());

    public static AuthenticationHeaderValue Bearer(FakeGitHubHandler handler) =>
        handler.Requests[0].Headers.Authorization
            ?? throw new InvalidOperationException("The request carried no Authorization header.");
}
