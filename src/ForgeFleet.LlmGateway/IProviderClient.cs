using System.Text.Json;

namespace ForgeFleet.LlmGateway;

/// <summary>
/// The only component that ever sees the upstream credential. It builds the outbound
/// request itself from deployment configuration, so no caller-supplied URL, path, or header
/// can reach the provider. SPEC LLM-01, LLM-05.
/// </summary>
public interface IProviderClient
{
    /// <summary>
    /// Forwards one chat-completions call. The returned body is the provider's own JSON,
    /// passed through unmodified so tool-call semantics are preserved.
    /// </summary>
    Task<ProviderResponse> CompleteAsync(
        ProviderRequest request,
        CancellationToken cancellationToken);

    /// <summary>
    /// Forwards one chat-completions call and hands back the provider's event stream without
    /// buffering it, so a chunk reaches the client as it was produced.
    /// </summary>
    /// <remarks>
    /// A refusal before the stream began is answered as a normal <see cref="ProviderResponse"/> with
    /// its status and body, because there is no stream to frame. Once the stream has begun the only
    /// failure that can still surface is a broken read, which <em>is</em> an exception: the caller
    /// charges the reservation and truncates the stream rather than pretending it completed.
    /// SPEC LLM-02, LLM-04, ADR-0016.
    /// </remarks>
    Task<ProviderStreamResponse> StreamAsync(
        ProviderRequest request,
        CancellationToken cancellationToken);
}
