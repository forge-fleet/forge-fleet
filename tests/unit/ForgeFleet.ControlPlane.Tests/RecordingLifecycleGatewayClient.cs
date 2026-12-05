using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.Contracts.Llm;

namespace ForgeFleet.ControlPlane.Tests;

public sealed class RecordingLifecycleGatewayClient : ILifecycleGatewayClient
{
    public List<string> Calls { get; } = [];
    public bool RevokeResult { get; set; } = true;
    public RevocationOutcome? RevokeOutcome { get; set; }
    public Exception? RevokeThrows { get; set; }
    public Exception? MintThrows { get; set; }
    public MintedCredential? MintResult { get; set; } = new(
        "test-finalization-token",
        DateTimeOffset.UtcNow.AddMinutes(30),
        5,
        2,
        1_000,
        500);
    public GatewayBudgetExtensionOutcome BudgetOutcome { get; set; } =
        GatewayBudgetExtensionOutcome.Applied(new BudgetExtension(5_000, 3_000, 20, 3));
    public (long Input, long Output, int Requests, int Concurrent)? LastBudgetExtension { get; private set; }
    public TaskCompletionSource<bool>? BudgetExtensionEntered { get; set; }
    public TaskCompletionSource<bool>? ContinueBudgetExtension { get; set; }
    public TaskCompletionSource<bool>? RevokeEntered { get; set; }
    public TaskCompletionSource<bool>? ContinueRevoke { get; set; }

    public Task<MintedCredential?> MintAsync(
        string attemptId,
        GrantScope scope,
        CancellationToken cancellationToken)
    {
        Calls.Add($"mint:{attemptId}:{scope}");
        return MintThrows is not null
            ? Task.FromException<MintedCredential?>(MintThrows)
            : Task.FromResult(MintResult);
    }

    public Task<bool> RevokeAsync(
        string attemptId,
        GrantScope? scope,
        CancellationToken cancellationToken)
    {
        Calls.Add($"revoke:{attemptId}:{scope?.ToString() ?? "all"}");
        return Task.FromResult(RevokeResult);
    }

    public async Task<RevocationOutcome> RevokeAttemptAsync(
        string attemptId,
        GrantScope? scope,
        CancellationToken cancellationToken)
    {
        Calls.Add($"revoke:{attemptId}:{scope?.ToString() ?? "all"}");
        RevokeEntered?.TrySetResult(true);

        if (ContinueRevoke is not null)
        {
            await ContinueRevoke.Task.WaitAsync(cancellationToken);
        }

        if (RevokeThrows is not null)
        {
            throw RevokeThrows;
        }

        return RevokeOutcome
            ?? (RevokeResult ? RevocationOutcome.Withdrawn(1) : RevocationOutcome.Unknown);
    }

    public async Task<GatewayBudgetExtensionOutcome> ExtendBudgetAsync(
        string attemptId,
        long inputTokenLimit,
        long outputTokenLimit,
        int requestLimit,
        int maxConcurrentRequests,
        CancellationToken cancellationToken)
    {
        Calls.Add($"extend:{attemptId}");
        LastBudgetExtension = (inputTokenLimit, outputTokenLimit, requestLimit, maxConcurrentRequests);
        BudgetExtensionEntered?.TrySetResult(true);
        if (ContinueBudgetExtension is not null)
        {
            await ContinueBudgetExtension.Task.WaitAsync(cancellationToken);
        }

        return BudgetOutcome;
    }
}
