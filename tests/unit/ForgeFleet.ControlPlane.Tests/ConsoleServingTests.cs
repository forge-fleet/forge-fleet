using System.Net;

namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// The one-origin host contract: the Control Plane image copies the console's Vite build into <c>wwwroot</c>, so a
/// browser route is answered with <c>index.html</c> while an unmatched API path stays an API <c>404</c>. The
/// repository does not commit the build output, so this test supplies the same two files the image would.
/// SPEC §16.10, ADR-0003.
/// </summary>
public sealed class ConsoleServingTests
{
    [Fact]
    public async Task The_console_is_served_from_the_control_plane_origin_without_swallowing_api_404s()
    {
        var webRoot = Directory.CreateTempSubdirectory("forgefleet-console-");
        try
        {
            await File.WriteAllTextAsync(
                Path.Combine(webRoot.FullName, "index.html"),
                "<!doctype html><title>Forge Fleet Console</title>");

            using var factory = new ControlPlaneFactory(
                "Host=127.0.0.1;Port=1;Database=unused;Username=unused;Password=unused",
                scoping: ProjectScopingOptions.NoClaim,
                webRoot: webRoot.FullName);
            using var client = factory.CreateClient();

            var page = await client.GetAsync("/tasks/42");
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
            Assert.Contains("Forge Fleet Console", await page.Content.ReadAsStringAsync(), StringComparison.Ordinal);

            var api = await client.GetAsync("/v1/no-such-route");
            Assert.Equal(HttpStatusCode.NotFound, api.StatusCode);
        }
        finally
        {
            webRoot.Delete(recursive: true);
        }
    }
}
