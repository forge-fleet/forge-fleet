namespace ForgeFleet.Contracts.Llm;

/// <summary>
/// Terminal state of one metered request. Distinct from the HTTP status so accounting can
/// describe a stream that failed after headers were sent. SPEC LLM-05.
/// </summary>
public enum ModelRequestStatus
{
    Succeeded,
    Denied,
    ProviderError,
    Cancelled,
}
