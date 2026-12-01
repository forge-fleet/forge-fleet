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
    /// passed through unmodified so tool-call and streaming semantics are preserved.
    /// </summary>
    Task<ProviderResponse> CompleteAsync(
        ProviderRequest request,
        CancellationToken cancellationToken);
}
