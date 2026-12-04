using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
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

    Task<bool> ExtendBudgetAsync(
        string attemptId,
        long inputTokenLimit,
        long outputTokenLimit,
        int requestLimit,
        CancellationToken cancellationToken);
}

public sealed record MintedCredential(
    string Token,
    DateTimeOffset ExpiresAt,
    int RequestLimit,
    int MaxConcurrentRequests,
    long InputTokenLimit,
    long OutputTokenLimit);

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

    public Task<bool> ExtendBudgetAsync(
        string attemptId,
        long inputTokenLimit,
        long outputTokenLimit,
        int requestLimit,
        CancellationToken cancellationToken) =>
        Task.FromResult(false);
}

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

    public async Task<bool> RevokeAsync(
        string attemptId,
        GrantScope? scope,
        CancellationToken cancellationToken)
    {
        var suffix = scope is null ? string.Empty : $"?scope={Uri.EscapeDataString(scope.Value.ToString())}";
        using var request = CreateRequest(HttpMethod.Delete, $"/v1/attempt-grants/{Uri.EscapeDataString(attemptId)}{suffix}");
        using var response = await http.SendAsync(request, cancellationToken);
        return response.IsSuccessStatusCode || response.StatusCode == System.Net.HttpStatusCode.NotFound;
    }

    public async Task<bool> ExtendBudgetAsync(
        string attemptId,
        long inputTokenLimit,
        long outputTokenLimit,
        int requestLimit,
        CancellationToken cancellationToken)
    {
        using var request = CreateRequest(HttpMethod.Put, $"/v1/attempt-grants/{Uri.EscapeDataString(attemptId)}/budget");
        request.Content = JsonContent.Create(
            new { inputTokenLimit, outputTokenLimit, requestLimit },
            options: Json);
        using var response = await http.SendAsync(request, cancellationToken);
        return response.IsSuccessStatusCode;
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
}
