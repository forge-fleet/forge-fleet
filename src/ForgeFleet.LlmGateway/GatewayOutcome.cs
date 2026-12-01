using ForgeFleet.Contracts.Llm;

namespace ForgeFleet.LlmGateway;

/// <summary>
/// What the Gateway decided about one chat-completions call. A closed result so the endpoint
/// layer only translates it to HTTP and never re-derives a policy decision. SPEC §16.3.
/// </summary>
public sealed record GatewayOutcome
{
    private GatewayOutcome() { }

    public required int StatusCode { get; init; }

    public required string Body { get; init; }

    /// <summary>Correlates the caller's request with the metered record. SPEC LLM-05.</summary>
    public string? RequestId { get; init; }

    public ModelAccessDenial Denial { get; init; } = ModelAccessDenial.None;

    /// <summary>Budget detail the caller may see: tokens it still has, never the provider key.</summary>
    public long? RemainingInputTokens { get; init; }

    public long? RemainingOutputTokens { get; init; }

    public static GatewayOutcome Forwarded(int statusCode, string body, string requestId) => new()
    {
        StatusCode = statusCode,
        Body = body,
        RequestId = requestId,
    };

    public static GatewayOutcome Refused(
        int statusCode,
        string detail,
        ModelAccessDenial denial,
        string requestId) => new()
        {
            StatusCode = statusCode,
            Body = detail,
            Denial = denial,
            RequestId = requestId,
        };
}
