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

    Task<GatewayBudgetExtensionOutcome> ExtendBudgetAsync(
        string attemptId,
        long inputTokenLimit,
        long outputTokenLimit,
        int requestLimit,
        int maxConcurrentRequests,
        CancellationToken cancellationToken);
}
