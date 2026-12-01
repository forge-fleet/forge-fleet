using System.Text.Json;

namespace ForgeFleet.LlmGateway;

/// <summary>
/// What the Gateway asks the provider for. The body already carries the model the grant allowed
/// and the output cap the Gateway imposed, so no second copy can disagree with it.
/// </summary>
public sealed record ProviderRequest
{
    public required JsonElement Body { get; init; }
}
