namespace ForgeFleet.LlmGateway;

/// <summary>
/// The one upstream the Gateway will talk to. The base URL is deployment configuration, not
/// request input: a caller cannot redirect a request to another host or path. SPEC LLM-05.
/// </summary>
public sealed class ProviderOptions
{
    public const string SectionName = "LlmGateway:Provider";

    /// <summary>OpenAI-compatible root, for example <c>https://ollama.com/v1</c>. A trailing slash is ignored.</summary>
    public string BaseUrl { get; set; } = string.Empty;

    /// <summary>
    /// The upstream credential. Read once into configuration and never returned, echoed, or
    /// logged; the agent only ever holds an attempt token. SPEC LLM-01.
    /// </summary>
    public string? ApiKey { get; set; }

    public int TimeoutSeconds { get; set; } = 300;

    /// <summary>Generation ceiling applied when the caller does not ask for one. SPEC LLM-02.</summary>
    public int DefaultMaxOutputTokens { get; set; } = 4_096;

    /// <summary>Hard ceiling on generation for any single request; larger values are clamped, not rejected.</summary>
    public int MaxOutputTokensPerRequest { get; set; } = 16_384;
}
