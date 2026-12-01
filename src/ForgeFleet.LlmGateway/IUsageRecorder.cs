using ForgeFleet.Contracts.Llm;

namespace ForgeFleet.LlmGateway;

/// <summary>
/// Sink for metered request records. Kept separate from the grant store so attribution can
/// outlive a grant and be shipped elsewhere without changing the request path. SPEC LLM-05.
/// </summary>
/// <remarks>
/// The interface is asynchronous and append/read shaped rather than a live collection, because
/// usage belongs to the shared store: any instance may answer the next query, so a record kept in
/// one process is invisible to the rest. There is no in-process implementation and no switch to
/// select one. AGENTS rule 4, ADR-0011.
/// </remarks>
public interface IUsageRecorder
{
    Task RecordAsync(ModelRequestRecord record, CancellationToken cancellationToken);

    /// <summary>Metered records for one attempt, oldest first. An unknown attempt is an empty list.</summary>
    Task<IReadOnlyList<ModelRequestRecord>> ReadAsync(string attemptId, CancellationToken cancellationToken);
}
