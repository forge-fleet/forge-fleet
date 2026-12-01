using ForgeFleet.Contracts.Llm;

namespace ForgeFleet.LlmGateway;

/// <summary>
/// Sink for metered request records. Kept separate from the grant store so attribution can
/// outlive a grant and be shipped elsewhere without changing the request path. SPEC LLM-05.
/// </summary>
public interface IUsageRecorder
{
    void Record(ModelRequestRecord record);
}
