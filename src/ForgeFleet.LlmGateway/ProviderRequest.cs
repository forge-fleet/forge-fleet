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
    /// Ask the provider to stream its answer as server-sent events. The caller's flag is copied here
    /// and echoed into the body, so the provider is told to stream exactly when the Gateway expects a
    /// stream rather than a JSON body. SPEC LLM-04, LLM-05.
    /// </summary>
    public bool Stream { get; init; }
}
