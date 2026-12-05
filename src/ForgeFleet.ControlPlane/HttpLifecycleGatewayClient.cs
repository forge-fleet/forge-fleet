using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.Contracts.Llm;

namespace ForgeFleet.ControlPlane;

public sealed class HttpLifecycleGatewayClient(HttpClient http, GatewayOptions options) : ILifecycleGatewayClient
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<MintedCredential?> MintAsync(
        string attemptId,
        GrantScope scope,
        CancellationToken cancellationToken)
    {
        using var request = CreateRequest(HttpMethod.Post, "/v1/attempt-grants");
        request.Content = JsonContent.Create(
            new
            {
                attemptId,
                scope = scope.ToString(),
            },
            options: Json);

        using var response = await http.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        var body = await response.Content.ReadFromJsonAsync<MintResponse>(Json, cancellationToken);
        return body is null
            ? null
            : new MintedCredential(
                body.Token,
                body.ExpiresAt,
                body.RequestLimit,
                body.MaxConcurrentRequests,
                body.InputTokenLimit,
                body.OutputTokenLimit);
    }

    public async Task<RevocationOutcome> RevokeAttemptAsync(
        string attemptId,
        GrantScope? scope,
        CancellationToken cancellationToken)
    {
        var suffix = scope is null ? string.Empty : $"?scope={Uri.EscapeDataString(scope.Value.ToString())}";
        using var request = CreateRequest(HttpMethod.Delete, $"/v1/attempt-grants/{Uri.EscapeDataString(attemptId)}{suffix}");
        using var response = await http.SendAsync(request, cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            // The Gateway has never seen this attempt: a genuine fault the caller surfaces.
            return RevocationOutcome.Unknown;
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new LifecycleGatewayUnavailableException(
                $"The LLM Gateway answered {(int)response.StatusCode} to a revoke for attempt '{attemptId}'.");
        }

        // 200 carries the number of credentials withdrawn; zero means the attempt had nothing live,
        // which is the desired end state and not a failure. SPEC §16.2, ADR-0026.
        var body = await response.Content.ReadFromJsonAsync<RevokeResponse>(Json, cancellationToken);
        return RevocationOutcome.Withdrawn(body?.Revoked ?? 0);
    }

    public async Task<bool> RevokeAsync(
        string attemptId,
        GrantScope? scope,
        CancellationToken cancellationToken)
    {
        var outcome = await RevokeAttemptAsync(attemptId, scope, cancellationToken);
        return outcome.AttemptFound;
    }

    public async Task<GatewayBudgetExtensionOutcome> ExtendBudgetAsync(
        string attemptId,
        long inputTokenLimit,
        long outputTokenLimit,
        int requestLimit,
        int maxConcurrentRequests,
        CancellationToken cancellationToken)
    {
        using var request = CreateRequest(HttpMethod.Put, $"/v1/attempt-grants/{Uri.EscapeDataString(attemptId)}/budget");
        request.Content = JsonContent.Create(
            new { inputTokenLimit, outputTokenLimit, requestLimit, maxConcurrentRequests },
            options: Json);
        using var response = await http.SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.Conflict)
        {
            return GatewayBudgetExtensionOutcome.BelowConsumedUsage;
        }

        if (!response.IsSuccessStatusCode)
        {
            return GatewayBudgetExtensionOutcome.Unavailable;
        }

        // 200 carries the limits the Gateway enforced after clamping to policy; those, not the request,
        // are what the run metadata must record. SPEC §15.2.
        var body = await response.Content.ReadFromJsonAsync<BudgetResponse>(Json, cancellationToken);
        return body is null
            ? GatewayBudgetExtensionOutcome.Unavailable
            : GatewayBudgetExtensionOutcome.Applied(new BudgetExtension(
                body.InputTokenLimit,
                body.OutputTokenLimit,
                body.RequestLimit,
                body.MaxConcurrentRequests));
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string path)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.OperatorToken);
        return request;
    }

    private sealed record MintResponse(
        string Token,
        DateTimeOffset ExpiresAt,
        int RequestLimit,
        int MaxConcurrentRequests,
        long InputTokenLimit,
        long OutputTokenLimit);

    private sealed record RevokeResponse(int Revoked);

    private sealed record BudgetResponse(
        long InputTokenLimit,
        long OutputTokenLimit,
        int RequestLimit,
        int MaxConcurrentRequests);
}
