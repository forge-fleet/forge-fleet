namespace ForgeFleet.Contracts.Runtime;

/// <summary>
/// The adapter boundary between the platform and a coding engine. Copilot CLI remains
/// the engine; the Supervisor is a small process that owns this interface. The SDK is
/// appropriate only where a PoC confirms the semantics, so every optional capability is
/// advertised rather than assumed. SPEC §16.7.
/// </summary>
/// <remarks>
/// Signatures mirror the conceptual interface in the specification. Checkpointing and
/// forced shutdown are platform capabilities and must not depend on the adapter
/// offering a same-named feature.
/// </remarks>
public interface IAgentRuntime
{
    RuntimeCapabilities Capabilities { get; }

    Task<RuntimeSession> StartAsync(AgentTask task, CancellationToken cancellationToken);

    /// <summary>
    /// Delivers an instruction. Must return <see cref="DeliveryStatus.Rejected"/> with a
    /// capability error when the requested mode is unsupported, and must never silently
    /// substitute a different mode. SPEC §16.3.
    /// </summary>
    Task<DeliveryResult> SteerAsync(string sessionId, AgentInstruction instruction, CancellationToken cancellationToken);

    /// <summary>Aborts the current turn. Does not guarantee the provider stops billing. SPEC LLM-04.</summary>
    Task AbortTurnAsync(string sessionId, CancellationToken cancellationToken);

    Task<RuntimeStatus> GetStatusAsync(string sessionId, CancellationToken cancellationToken);

    IAsyncEnumerable<RuntimeEvent> EventsAsync(string sessionId, CancellationToken cancellationToken);
}
