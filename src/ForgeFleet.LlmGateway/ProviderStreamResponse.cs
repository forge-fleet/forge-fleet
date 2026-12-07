namespace ForgeFleet.LlmGateway;

/// <summary>
/// A streaming provider answer. When the provider answered without a stream — a refusal, or a JSON
/// body it chose instead — there is nothing to frame: <see cref="NonStreamed"/> carries the status
/// and body the Gateway forwards as it would on the non-streaming path. Otherwise
/// <see cref="Events"/> is the provider's stream, which the caller must enumerate.
/// </summary>
public sealed record ProviderStreamResponse
{
    private ProviderStreamResponse() { }

    /// <summary>The provider's status, forwarded unchanged on either shape.</summary>
    public required int StatusCode { get; init; }

    /// <summary>
    /// Set when the provider answered without a stream — a refusal, or a success it chose to send as
    /// one JSON body. There is no stream to frame, so the Gateway forwards this as it would on the
    /// non-streaming path rather than inventing events. SPEC LLM-05, §16.3.
    /// </summary>
    public ProviderResponse? NonStreamed { get; init; }

    /// <summary>
    /// The provider's events, in order, or empty when it did not stream. Ownership of the upstream
    /// connection travels with the sequence: it is disposed when enumeration finishes or the consumer
    /// stops early, which is what closes the upstream request on a client disconnect. SPEC LLM-04.
    /// </summary>
    public IAsyncEnumerable<ProviderStreamEvent> Events { get; init; } = NoEvents();

    public bool IsStreaming => NonStreamed is null;

    public static ProviderStreamResponse Streamed(int statusCode, IAsyncEnumerable<ProviderStreamEvent> events) =>
        new() { StatusCode = statusCode, Events = events };

    public static ProviderStreamResponse NotStreamed(ProviderResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);
        return new() { StatusCode = response.StatusCode, NonStreamed = response };
    }

    private static async IAsyncEnumerable<ProviderStreamEvent> NoEvents()
    {
        await Task.CompletedTask.ConfigureAwait(false);
        yield break;
    }
}
