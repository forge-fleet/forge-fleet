namespace ForgeFleet.ControlPlane.AgentRuns;

/// <summary>
/// Why a create could not mint a run. Each value is an explicit refusal so a client is never left
/// believing a second run exists when the attempt already had one. SPEC §12.3, §16.3.
/// </summary>
public enum CreateRunConflictReason
{
    /// <summary>
    /// The attempt already has a run created under a different idempotency key, or with different
    /// task or agent details. A run is one attempt's execution, so this is a conflict rather than a
    /// replay: answering with the stored run would report success for a create that never happened.
    /// SPEC §10, §16.3, §16.4.
    /// </summary>
    AttemptAlreadyHasRun,
}
