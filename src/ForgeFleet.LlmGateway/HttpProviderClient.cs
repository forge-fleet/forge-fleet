using System.Net.Http.Headers;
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

        using var response = await httpClient.SendAsync(
            message,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);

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
