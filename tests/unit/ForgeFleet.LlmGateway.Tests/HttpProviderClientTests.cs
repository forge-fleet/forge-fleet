using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace ForgeFleet.LlmGateway.Tests;

/// <summary>
/// Records the request a client actually produced. Tests assert on the URI and headers, which is
/// where URL-construction and credential-placement bugs live.
/// </summary>
public sealed class RecordingHandler(string body = "{}") : HttpMessageHandler
{
    public List<HttpRequestMessage> Requests { get; } = [];

    public List<string> RequestBodies { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        Requests.Add(request);

        if (request.Content is not null)
        {
            RequestBodies.Add(await request.Content.ReadAsStringAsync(cancellationToken));
        }

        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
    }
}

/// <summary>
/// Exercises the real HTTP client, which the endpoint tests bypass by substituting
/// <see cref="IProviderClient"/>. These cover the two properties the Gateway depends on at the
/// network edge: the URL comes from configuration plus a fixed path, and the key is attached here
/// and nowhere else. SPEC LLM-01, LLM-05.
/// </summary>
public sealed class HttpProviderClientTests
{
    private static HttpProviderClient CreateClient(
        RecordingHandler handler,
        string baseUrl,
        string? apiKey = "sk-test-provider-key-never-leak")
    {
        var options = Options.Create(new ProviderOptions { BaseUrl = baseUrl, ApiKey = apiKey });
        return new HttpProviderClient(new HttpClient(handler), options);
    }

    private static ProviderRequest RequestFor(string json) => new()
    {
        Body = JsonDocument.Parse(json).RootElement.Clone(),
    };

    private const string SimpleBody = """{ "model": "deepseek-v4.1-flash:cloud", "messages": [] }""";

    [Theory]
    [InlineData("https://provider.test/v1", "https://provider.test/v1/chat/completions")]
    [InlineData("https://provider.test/v1/", "https://provider.test/v1/chat/completions")]
    [InlineData("https://provider.test", "https://provider.test/chat/completions")]
    public async Task TheEndpoint_IsTheConfiguredRootPlusTheFixedPath(string baseUrl, string expected)
    {
        var handler = new RecordingHandler();

        await CreateClient(handler, baseUrl).CompleteAsync(RequestFor(SimpleBody), CancellationToken.None);

        Assert.Equal(expected, Assert.Single(handler.Requests).RequestUri!.AbsoluteUri);
    }

    [Fact]
    public async Task AUrlInTheRequestBody_CannotRedirectTheCall()
    {
        // The body is the caller's; if it could steer the target, arbitrary upstream paths or a
        // second host would become reachable. SPEC LLM-05.
        var handler = new RecordingHandler();
        const string body = """
            {
              "model": "deepseek-v4.1-flash:cloud",
              "url": "https://evil.test/v1/admin",
              "base_url": "https://evil.test",
              "path": "../../secrets"
            }
            """;

        await CreateClient(handler, "https://provider.test/v1")
            .CompleteAsync(RequestFor(body), CancellationToken.None);

        Assert.Equal(
            "https://provider.test/v1/chat/completions",
            Assert.Single(handler.Requests).RequestUri!.AbsoluteUri);
    }

    [Fact]
    public async Task TheKeyIsAttachedAsABearerCredentialHere()
    {
        var handler = new RecordingHandler();

        await CreateClient(handler, "https://provider.test/v1")
            .CompleteAsync(RequestFor(SimpleBody), CancellationToken.None);

        var authorization = Assert.Single(handler.Requests).Headers.Authorization;
        Assert.NotNull(authorization);
        Assert.Equal("Bearer", authorization.Scheme);
        Assert.Equal("sk-test-provider-key-never-leak", authorization.Parameter);
    }

    [Fact]
    public async Task TheClient_AddsNoKey_WhenNoneIsConfigured()
    {
        // An not configured key must not become an empty bearer header that the provider rejects
        // in a confusing way.
        var handler = new RecordingHandler();

        await CreateClient(handler, "https://provider.test/v1", apiKey: null)
            .CompleteAsync(RequestFor(SimpleBody), CancellationToken.None);

        Assert.Null(Assert.Single(handler.Requests).Headers.Authorization);
    }

    [Fact]
    public async Task ReportedUsage_IsReadFromTheProviderBody()
    {
        var handler = new RecordingHandler(
            """{ "usage": { "prompt_tokens": 12, "completion_tokens": 3 } }""");

        var response = await CreateClient(handler, "https://provider.test/v1")
            .CompleteAsync(RequestFor(SimpleBody), CancellationToken.None);

        Assert.Equal(12, response.Usage?.PromptTokens);
        Assert.Equal(3, response.Usage?.CompletionTokens);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("not json")]
    [InlineData("""{ "usage": "unexpected" }""")]
    public async Task AMissingOrMalformedUsage_IsReportedAsUnknownRatherThanZero(string body)
    {
        // Unknown must stay unknown: the Gateway holds the reservation instead of assuming free.
        var handler = new RecordingHandler(body);

        var response = await CreateClient(handler, "https://provider.test/v1")
            .CompleteAsync(RequestFor(SimpleBody), CancellationToken.None);

        Assert.Null(response.Usage?.PromptTokens);
        Assert.Null(response.Usage?.CompletionTokens);
    }
}
