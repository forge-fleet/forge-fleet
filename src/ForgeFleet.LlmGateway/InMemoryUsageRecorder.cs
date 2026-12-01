using ForgeFleet.Contracts.Llm;

namespace ForgeFleet.LlmGateway;

/// <summary>
/// Keeps the most recent records in memory for inspection and tests. Bounded so a long run
/// cannot grow without limit. SPEC LLM-05.
/// </summary>
public sealed class InMemoryUsageRecorder(int capacity = 1_000) : IUsageRecorder
{
    private readonly Lock _gate = new();
    private readonly Queue<ModelRequestRecord> _records = new();

    public void Record(ModelRequestRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);

        lock (_gate)
        {
            _records.Enqueue(record);
            while (_records.Count > capacity)
            {
                _records.Dequeue();
            }
        }
    }

    public IReadOnlyList<ModelRequestRecord> Records
    {
        get
        {
            lock (_gate)
            {
                return _records.ToArray();
            }
        }
    }
}
