using System.Net;
using System.Text;
using System.Text.Json;

namespace ForgeFleet.Integrations.Tests;

/// <summary>
/// Stands in for api.github.com. It records the request it received so tests can assert what
/// was actually asked for, and answers with a token whose shape matches GitHub's.
/// </summary>
public sealed class FakeGitHubHandler : HttpMessageHandler
{
    public List<HttpRequestMessage> Requests { get; } = [];

    public List<string> RequestBodies { get; } = [];

    public HttpStatusCode StatusCode { get; set; } = HttpStatusCode.Created;

    /// <summary>
    /// The status a revoke gets. Kept apart from <see cref="StatusCode"/> because a mint answers 201 and a revoke
    /// answers 204, and setting one must not silently change the other.
    /// </summary>
    public HttpStatusCode RevokeStatusCode { get; set; } = HttpStatusCode.NoContent;

    public DateTimeOffset ExpiresAt { get; set; } = DateTimeOffset.UnixEpoch.AddHours(1);

    public string TokenValue { get; set; } = "ghs_fake_installation_token";

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        Requests.Add(request);

        if (request.Content is not null)
        {
            RequestBodies.Add(await request.Content.ReadAsStringAsync(cancellationToken));
        }

        if (request.Method == HttpMethod.Delete)
        {
            return new HttpResponseMessage(RevokeStatusCode);
        }

        if (StatusCode != HttpStatusCode.Created)
        {
            return new HttpResponseMessage(StatusCode)
            {
                Content = new StringContent("""{ "message": "Resource not accessible by integration" }"""),
            };
        }

        var body = JsonSerializer.Serialize(new
        {
            token = TokenValue,
            expires_at = ExpiresAt,
            permissions = new { contents = "write" },
        });

        return new HttpResponseMessage(HttpStatusCode.Created)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
    }
}
