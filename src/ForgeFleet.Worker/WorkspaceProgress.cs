namespace ForgeFleet.Worker;

/// <summary>
/// Tracks which held run this Worker has already provisioned in this process. A cache of "the run whose
/// namespace I applied", derivable from the Control Plane's own <c>WorkspaceId</c> record, so losing it costs
/// one idempotent re-apply and changes no decision (SPEC §16.8, AGENTS.md rule 4).
/// </summary>
/// <remarks>
/// The reconciler re-applies on a fresh claim even when this says it is done: a Worker that restarted cannot
/// trust an in-memory marker, and the apply converges. The marker only avoids re-applying a workspace on every
/// poll of a run this process already provisioned.
/// </remarks>
public sealed class WorkspaceProgress
{
    private readonly Lock _gate = new();
    private string? _provisionedRunId;
    private long _provisionedEpoch;

    /// <summary>Whether this process has already applied and recorded the workspace for this run at this epoch.</summary>
    public bool IsDone(string runId, long leaseEpoch)
    {
        lock (_gate)
        {
            return string.Equals(_provisionedRunId, runId, StringComparison.Ordinal) && _provisionedEpoch == leaseEpoch;
        }
    }

    public void MarkDone(string runId, long leaseEpoch)
    {
        lock (_gate)
        {
            _provisionedRunId = runId;
            _provisionedEpoch = leaseEpoch;
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            _provisionedRunId = null;
            _provisionedEpoch = 0;
        }
    }
}
