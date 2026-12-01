namespace ForgeFleet.LlmGateway;

/// <summary>Provider reply: status, raw JSON, and any usage the provider reported.</summary>
public sealed record ProviderResponse
{
    public required int StatusCode { get; init; }

    public required string Body { get; init; }

    public required ChatCompletionUsage? Usage { get; init; }

    public bool IsSuccess => StatusCode is >= 200 and < 300;
}
