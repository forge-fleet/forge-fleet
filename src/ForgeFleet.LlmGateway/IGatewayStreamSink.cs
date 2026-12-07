namespace ForgeFleet.LlmGateway;

/// <summary>
/// Where a streamed provider answer goes. The Gateway owns admission, forwarding, and metering; the
/// endpoint owns the response. Keeping the writes behind this interface is what lets one admission
/// sequence serve both the JSON and the event-stream paths, so the token, allowlist, and caps are
/// enforced identically on both. SPEC §15.2.
/// </summary>
/// <remarks>
/// The Gateway writes nothing before admission succeeds, so a refusal still answers with its own
/// status and JSON body. <see cref="Started"/> tells the endpoint the response is already committed
/// and it must not write a second one.
/// </remarks>
public interface IGatewayStreamSink
{
    /// <summary>True once the response status and headers have been sent.</summary>
    bool Started { get; }

    /// <summary>Sets a response header. Valid only before <see cref="StartAsync"/>.</summary>
    void SetHeader(string name, string value);

    /// <summary>Commits a successful <c>text/event-stream</c> response with status 200.</summary>
    Task StartAsync(CancellationToken cancellationToken);

    /// <summary>Forwards one provider event unchanged and flushes it, so a chunk is not held back. SPEC LLM-04.</summary>
    Task WriteAsync(ReadOnlyMemory<byte> frame, CancellationToken cancellationToken);

    /// <summary>
    /// Ends the client connection without a well-formed end, for a provider that failed after the
    /// response was committed. A truncated stream is honest; a fabricated final event is not.
    /// SPEC LLM-04.
    /// </summary>
    void Abort();
}
