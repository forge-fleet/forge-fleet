using System.Net;
using System.Net.Http.Headers;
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
        HttpMessageHandler handler,
        string baseUrl,
        string? apiKey = "sk-test-provider-key-never-leak")
    {
        var options = Options.Create(new ProviderOptions { BaseUrl = baseUrl, ApiKey = apiKey });
        return new HttpProviderClient(new HttpClient(handler), options);
    }

    private static ProviderRequest RequestFor(string json, bool stream = false) => new()
    {
        Body = JsonElement.Parse(json),
        Stream = stream,
    };

    private const string SimpleBody = """{ "model": "deepseek-v4.1-flash:cloud", "messages": [] }""";

    private const string StreamingBody =
        """{ "model": "deepseek-v4.1-flash:cloud", "stream": true, "messages": [] }""";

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

    [Fact]
    public async Task Streaming_ForwardsEachEventInOrderAndReadsItsUsage()
    {
        const string events =
            """
            data: {"choices":[{"delta":{"content":"a"}}]}

            data: {"choices":[{"delta":{"content":"b"}}],"usage":{"prompt_tokens":9,"completion_tokens":2}}

            data: [DONE]

            """;
        var handler = new StreamingHandler(events);

        var response = await CreateClient(handler, "https://provider.test/v1")
            .StreamAsync(RequestFor(StreamingBody, stream: true), CancellationToken.None);

        Assert.True(response.IsStreaming);
        Assert.Equal(200, response.StatusCode);
        Assert.Contains(
            Assert.Single(handler.Requests).Headers.Accept,
            accept => accept.MediaType == "text/event-stream");

        var received = new List<ProviderStreamEvent>();
        await foreach (var item in response.Events)
        {
            received.Add(item);
        }

        // The terminator stops the read and is flagged, so the Gateway settles there instead of
        // waiting for the socket to close. Without this a keep-alive body holds the claim.
        Assert.Equal(3, received.Count);
        Assert.True(received[2].IsCompletion);
        Assert.Equal("data: {\"choices\":[{\"delta\":{\"content\":\"a\"}}]}\n\n", Encoding.UTF8.GetString(received[0].Data.Span));
        Assert.Null(received[0].Usage);
        Assert.Equal(9, received[1].Usage?.PromptTokens);
        Assert.Equal(2, received[1].Usage?.CompletionTokens);
        Assert.Null(received[2].Usage);
    }

    [Fact]
    public async Task Streaming_ABodyThatEndsMidEvent_IsFlaggedTruncated()
    {
        // EOF terminates an SSE body just as cleanly as a blank line. Only the missing terminator
        // tells them apart, so the last event must say it was cut off.
        const string events = "data: {\"choices\":[{\"delta\":{\"content\":\"a\"}}]}\n\ndata: {\"choi";
        var handler = new StreamingHandler(events);

        var response = await CreateClient(handler, "https://provider.test/v1")
            .StreamAsync(RequestFor(StreamingBody, stream: true), CancellationToken.None);

        var received = new List<ProviderStreamEvent>();
        await foreach (var item in response.Events)
        {
            received.Add(item);
        }

        Assert.Equal(2, received.Count);
        Assert.False(received[0].IsTruncated);
        Assert.True(received[1].IsTruncated);
    }

    [Fact]
    public async Task Streaming_CrlfFraming_IsNormalisedToLf()
    {
        // The relay is not a byte copy: it emits the LF framing an SSE client parses.
        const string events = "data: {\"a\":1}\r\n\r\n";
        var handler = new StreamingHandler(events);

        var response = await CreateClient(handler, "https://provider.test/v1")
            .StreamAsync(RequestFor(StreamingBody, stream: true), CancellationToken.None);

        var received = new List<ProviderStreamEvent>();
        await foreach (var item in response.Events)
        {
            received.Add(item);
        }

        Assert.Equal("data: {\"a\":1}\n\n", Encoding.UTF8.GetString(Assert.Single(received).Data.Span));
    }

    [Fact]
    public async Task Streaming_ABodyReadThatFailsOnANonStreamedAnswer_IsNotASilentLeak()
    {
        // The non-streamed branch reads a whole body; a reset mid-read must surface as an exception the
        // caller can map, not a 500, and the response must still be disposed.
        var handler = new FailingBodyHandler();

        // HttpClient wraps a body-read IOException in HttpRequestException, which the Gateway maps to
        // 502; the point here is that it surfaces at all and that the connection is released.
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => CreateClient(handler, "https://provider.test/v1")
            .StreamAsync(RequestFor(StreamingBody, stream: true), CancellationToken.None));

        Assert.True(handler.Disposed, "A failed body read leaked the HttpResponseMessage.");
    }

    [Fact]
    public async Task Streaming_AJsonAnswerIsNotAStream()
    {
        // A provider that ignores `stream` and answers one JSON body has no stream to frame;
        // forwarding it as a normal response is what keeps the body the caller sees.
        var handler = new StreamingHandler("""{ "error": "no such model" }""", mediaType: "application/json");

        var response = await CreateClient(handler, "https://provider.test/v1")
            .StreamAsync(RequestFor(StreamingBody, stream: true), CancellationToken.None);

        Assert.False(response.IsStreaming);
        Assert.Equal("""{ "error": "no such model" }""", response.NonStreamed?.Body);
    }

    [Fact]
    public async Task Streaming_AnErrorStatusIsNotAStreamAndKeepsItsBody()
    {
        // A real 4xx has its own arm: the status, not just the media type, decides there is no stream.
        var handler = new StreamingHandler(
            """{ "error": "no such model" }""",
            status: HttpStatusCode.BadRequest);

        var response = await CreateClient(handler, "https://provider.test/v1")
            .StreamAsync(RequestFor(StreamingBody, stream: true), CancellationToken.None);

        Assert.False(response.IsStreaming);
        Assert.Equal(400, response.StatusCode);
        Assert.Equal("""{ "error": "no such model" }""", response.NonStreamed?.Body);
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
