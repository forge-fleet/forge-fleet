using ForgeFleet.Contracts.Llm;

namespace ForgeFleet.ControlPlane;

/// <summary>A fail-closed client used when the Gateway is not configured.</summary>
public sealed class DisabledLifecycleGatewayClient : ILifecycleGatewayClient
{
    public Task<MintedCredential?> MintAsync(
        string attemptId,
        GrantScope scope,
        CancellationToken cancellationToken) =>
        Task.FromResult<MintedCredential?>(null);

    public Task<bool> RevokeAsync(
        string attemptId,
        GrantScope? scope,
        CancellationToken cancellationToken) =>
        Task.FromResult(false);

    public Task<RevocationOutcome> RevokeAttemptAsync(
        string attemptId,
        GrantScope? scope,
        CancellationToken cancellationToken) =>
        Task.FromResult(RevocationOutcome.Unknown);

    public Task<GatewayBudgetExtensionOutcome> ExtendBudgetAsync(
        string attemptId,
        long inputTokenLimit,
        long outputTokenLimit,
        int requestLimit,
        int maxConcurrentRequests,
        CancellationToken cancellationToken) =>
        Task.FromResult(GatewayBudgetExtensionOutcome.Unavailable);
}
