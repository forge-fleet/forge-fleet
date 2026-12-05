using ForgeFleet.Contracts.Llm;

namespace ForgeFleet.ControlPlane;

public interface ILifecycleGatewayClient
{
    Task<MintedCredential?> MintAsync(
        string attemptId,
        GrantScope scope,
        CancellationToken cancellationToken);

    Task<bool> RevokeAsync(
        string attemptId,
        GrantScope? scope,
        CancellationToken cancellationToken);

    /// <summary>
    /// Withdraws the attempt's credentials and reports what happened, so a caller can tell an attempt
    /// with nothing live left (success, the desired end state) from one the Gateway does not know
    /// (a failure). The Gateway is authoritative for revocation regardless of agent state or instance.
    /// SPEC §16.2, §15.2, ADR-0026.
    /// </summary>
    Task<RevocationOutcome> RevokeAttemptAsync(
        string attemptId,
        GrantScope? scope,
        CancellationToken cancellationToken);

    Task<GatewayBudgetExtensionOutcome> ExtendBudgetAsync(
        string attemptId,
        long inputTokenLimit,
        long outputTokenLimit,
        int requestLimit,
        int maxConcurrentRequests,
        CancellationToken cancellationToken);
}
