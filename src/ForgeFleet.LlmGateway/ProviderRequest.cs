using System.Text.Json;

namespace ForgeFleet.LlmGateway;

/// <summary>
/// What the Gateway asks the provider for. The body already carries the model the grant allowed
/// and the output cap the Gateway imposed, so no second copy can disagree with it.
/// </summary>
public sealed record ProviderRequest
{
    public required JsonElement Body { get; init; }

    /// <summary>
    /// Ask the provider to stream its answer as server-sent events. The body still carries
    /// <c>stream: false</c> because the Gateway overwrites it; this is the transport choice, not the
    /// caller's. SPEC LLM-04, LLM-05.
    /// </summary>
    public bool Stream { get; init; }
}
