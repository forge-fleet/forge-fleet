using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using ForgeFleet.Shared;
using Microsoft.Extensions.Options;

namespace ForgeFleet.LlmGateway;

/// <summary>
/// OpenAI-compatible HTTP client. The API key is attached here and nowhere else; it is never
/// copied into a response, a record, or a log message. SPEC LLM-01.
/// </summary>
public sealed class HttpProviderClient(HttpClient httpClient, IOptions<ProviderOptions> options) : IProviderClient
{
    private ProviderOptions Policy => options.Value;

    /// <summary>
    /// The only upstream path the Gateway will call, under the configured root. A literal rather
    /// than something assembled from request input, so a caller cannot reach another provider
    /// endpoint. SPEC LLM-05.
    /// </summary>
    /// <remarks>
    /// Suppresses S1075 ("remove this hardcoded path"), which is about keeping a URL in one place
    /// rather than inlined. The path is here and nowhere else, and it must not become caller
    /// input; that is the property the rule would invite us to break.
    /// </remarks>
    [SuppressMessage(
        "Minor Code Smell",
        "S1075:URIs should not be hardcoded",
        Justification = "A fixed endpoint path under the configured root is the security property: the URL must not come from a caller.")]
    private const string ChatCompletionsPath = "chat/completions";

    public async Task<ProviderResponse> CompleteAsync(
        ProviderRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);

        var body = await response.Content
            .ReadAsStringAsync(cancellationToken)
            .ConfigureAwait(false);

        return new ProviderResponse
        {
            StatusCode = (int)response.StatusCode,
            Body = body,
            Usage = ParseUsage(body),
        };
    }

    public async Task<ProviderStreamResponse> StreamAsync(
        ProviderRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        // Headers are read before any event, so a refusal is still a normal response the caller can
        // forward with the provider's status and body. The response is owned by the branch that takes
        // it: a non-streamed body is read and the response disposed in this frame — including when the
        // read throws, so a reset body cannot leak the connection — while a streamed one is handed to
        // the sequence that disposes it when enumeration ends. SPEC LLM-04.
        var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);

        // A refusal, or a provider that ignored the request to stream, is a body rather than an
        // event stream. Both are forwarded as they are; the Gateway does not fabricate frames.
        if (!response.IsSuccessStatusCode || !IsEventStream(response))
        {
            try
            {
                var body = await response.Content
                    .ReadAsStringAsync(cancellationToken)
                    .ConfigureAwait(false);

                return ProviderStreamResponse.NotStreamed(new ProviderResponse
                {
                    StatusCode = (int)response.StatusCode,
                    Body = body,
                    Usage = ParseUsage(body),
                });
            }
            finally
            {
                response.Dispose();
            }
        }

        // The stream owns the response from here: disposing it — on the last event, a provider
        // failure, or a client disconnect that stops enumeration early — closes the upstream
        // connection, which is what stops the provider generating work nothing is reading.
        // SPEC LLM-04.
        return ProviderStreamResponse.Streamed(
            (int)response.StatusCode,
            ReadEventsAsync(response, cancellationToken));
    }

    private async Task<HttpResponseMessage> SendAsync(ProviderRequest request, CancellationToken cancellationToken)
    {
        // The provider key is attached here and nowhere else; it never reaches a record, a response,
        // or a log. SPEC LLM-01.
        using var message = new HttpRequestMessage(
            HttpMethod.Post,
            EndpointFor(Policy.BaseUrl, ChatCompletionsPath))
        {
            Content = JsonContent.Create(request.Body),
        };

        if (!string.IsNullOrWhiteSpace(Policy.ApiKey))
        {
            message.Headers.Authorization =
                new AuthenticationHeaderValue("Bearer", Policy.ApiKey);
        }

        if (request.Stream)
        {
            message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        }

        // ResponseHeadersRead is what makes streaming possible: the body is read as it arrives
        // instead of buffered into a single string before the caller sees anything. The request
        // message is fully sent by the time headers return, so disposing it here is safe.
        return await httpClient
            .SendAsync(message, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
    }

    private static bool IsEventStream(HttpResponseMessage response) =>
        string.Equals(
            response.Content.Headers.ContentType?.MediaType,
            "text/event-stream",
            StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Reads the provider's server-sent events as they arrive. The upstream body is read line by
    /// line, so a chunk is forwarded when the provider produced it rather than when the whole answer
    /// is complete. A read that fails throws, which the caller treats as a broken stream and charges;
    /// a body that ends mid-event yields a truncated frame for the same reason, and the caller drops
    /// it rather than forwarding half an event. SPEC LLM-02, LLM-04, ADR-0016.
    /// </summary>
    private static async IAsyncEnumerable<ProviderStreamEvent> ReadEventsAsync(
        HttpResponseMessage response,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using (response)
        {
            await using var body = await response.Content
                .ReadAsStreamAsync(cancellationToken)
                .ConfigureAwait(false);
            using var reader = new StreamReader(body, Encoding.UTF8, detectEncodingFromByteOrderMarks: false);

            var frame = new MemoryStream();

            while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
            {
                // `[DONE]` is the provider's own end of the answer. Reading further would make "the
                // socket closed" the completion test: a keep-alive connection would hold the claim,
                // the heartbeat and the reservation until the HTTP timeout, and a reset after a
                // complete answer would charge a request the provider already finished. Stop here.
                if (IsDoneLine(line))
                {
                    if (frame.Length > 0)
                    {
                        yield return ReadFrame(FrameBytes(frame));
                    }

                    yield return new ProviderStreamEvent
                    {
                        Data = Encoding.UTF8.GetBytes("data: [DONE]\n\n"),
                        IsCompletion = true,
                    };

                    yield break;
                }

                // An empty line terminates one server-sent event. Lines are re-emitted with LF, which
                // is what an SSE client parses, so a provider that writes CRLF does not have its
                // framing copied into the client's parser. SPEC LLM-04.
                if (line.Length == 0)
                {
                    if (frame.Length == 0)
                    {
                        continue;
                    }

                    yield return ReadFrame(FrameBytes(frame));
                    frame.SetLength(0);
                    continue;
                }

                await frame.WriteAsync(Encoding.UTF8.GetBytes(line), cancellationToken).ConfigureAwait(false);

                // The line terminator is re-emitted rather than copied: LF is what an SSE client
                // parses, and the reader has already consumed whatever the provider wrote.
                await frame.WriteAsync(new byte[] { (byte)'\n' }, cancellationToken).ConfigureAwait(false);
            }

            // A frame that never got its terminating blank line is flagged rather than presented as
            // complete. The caller drops it — half an event would leave the client's parser unable to
            // finish — and charges the request. SPEC LLM-04.
            if (frame.Length > 0)
            {
                yield return ReadFrame(FrameBytes(frame)) with { IsTruncated = true };
            }
        }
    }

    /// <summary>One event's text: its lines and the blank line that terminates it. SPEC LLM-04.</summary>
    private static byte[] FrameBytes(MemoryStream frame) => [.. frame.ToArray(), (byte)'\n'];

    /// <summary>The provider's terminator, however it padded the value.</summary>
    private static bool IsDoneLine(string line) =>
        line.StartsWith("data:", StringComparison.Ordinal)
        && string.Equals(line["data:".Length..].Trim(), "[DONE]", StringComparison.Ordinal);

    /// <summary>
    /// Extracts what the Gateway must meter from one forwarded event: the provider's usage report.
    /// Everything else is opaque payload and is deliberately not logged. SPEC LLM-03, LLM-05.
    /// </summary>
    private static ProviderStreamEvent ReadFrame(byte[] data)
    {
        var payload = DataLines(Encoding.UTF8.GetString(data));

        // The OpenAI terminator carries no usage, so it can never be read as an answer whose usage
        // is zero. Metering does not depend on seeing it: a stream that ends cleanly without it is
        // still a complete answer.
        return new ProviderStreamEvent
        {
            Data = data,
            Usage = payload is "[DONE]" or "" ? null : ParseUsage(payload),
        };
    }

    /// <summary>Joins the <c>data:</c> lines of one event, the payload a JSON-consuming client sees.</summary>
    private static string DataLines(string text)
    {
        var builder = new StringBuilder();
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!line.StartsWith("data:", StringComparison.Ordinal))
            {
                continue;
            }

            var value = line["data:".Length..];
            if (builder.Length > 0)
            {
                builder.Append('\n');
            }

            builder.Append(value.AsSpan().TrimStart(' '));
        }

        return builder.ToString();
    }

    /// <summary>
    /// The vetted chat-completions endpoint under a configured root. The request cannot supply a
    /// URL, so arbitrary upstream paths remain unreachable. SPEC LLM-05.
    /// </summary>
    internal static Uri EndpointFor(string baseUrl, string relativePath) =>
        EndpointUrl.Resolve(baseUrl, relativePath);

    private static ChatCompletionUsage? ParseUsage(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            if (!document.RootElement.TryGetProperty("usage", out var usage)
                || usage.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            return new ChatCompletionUsage
            {
                PromptTokens = ReadInt(usage, "prompt_tokens"),
                CompletionTokens = ReadInt(usage, "completion_tokens"),
            };
        }
        catch (JsonException)
        {
            // A non-JSON body is still a provider answer; usage simply stays unknown.
            return null;
        }
    }

    private static int? ReadInt(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var value) && value.TryGetInt32(out var parsed)
            ? parsed
            : null;
}
