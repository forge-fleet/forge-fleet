using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.ControlPlaneClients;
using ForgeFleet.Shared;

namespace ForgeFleet.Worker;

/// <summary>
/// The Worker's outbound client for the workspace lifecycle API: record a created namespace, report a
/// cleanup step, and list what still needs deleting. It translates every transport or protocol failure into
/// a result the reconciler acts on without knowing about HTTP. SPEC §11.2, §16.8, LC-13.
/// </summary>
/// <remarks>
/// Nothing here invents a workspace or a cleanup success. A call that fails is reported as a refusal or an
/// empty list, never retried into a guess: the Control Plane's record is the platform's, and a Worker that
/// assumed its own write landed would report a deletion it cannot prove (SPEC §11.4, ADR-0023).
/// </remarks>
public sealed class ControlPlaneWorkspaceClient(
    HttpClient http,
    WorkerControlPlaneOptions options,
    ILogger<ControlPlaneWorkspaceClient> logger) : IWorkspaceControlPlaneClient
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<bool> RecordWorkspaceAsync(
        long runId,
        string workspaceId,
        long leaseEpoch,
        CancellationToken cancellationToken)
    {
        using var request = CreateRequest(
            HttpMethod.Put,
            $"/v1/workers/{Uri.EscapeDataString(options.WorkerId)}/runs/{runId.ToString(CultureInfo.InvariantCulture)}/workspace");
        request.Content = JsonContent.Create(new { leaseEpoch, workspaceId });

        try
        {
            using var response = await http.SendAsync(request, cancellationToken);

            // 204 is the recorded answer; 409 is a fence or a conflict, which the reconciler must not
            // retry into a second namespace. Both are "not accepted" to the caller. SPEC §11.3.
            if (response.StatusCode is HttpStatusCode.NoContent)
            {
                return true;
            }

            logger.LogWarning(
                "Recording workspace {WorkspaceId} for run {RunId} answered {StatusCode}; the record did not land.",
                workspaceId,
                runId,
                (int)response.StatusCode);
            return false;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Control Plane unreachable while recording workspace {WorkspaceId}.", workspaceId);
            return false;
        }
    }

    public async Task<bool> ReportCleanupAsync(
        long runId,
        CleanupStatus status,
        long leaseEpoch,
        string? detail,
        CancellationToken cancellationToken)
    {
        using var request = CreateRequest(
            HttpMethod.Put,
            $"/v1/workers/{Uri.EscapeDataString(options.WorkerId)}/runs/{runId.ToString(CultureInfo.InvariantCulture)}/cleanup");
        request.Content = JsonContent.Create(new { leaseEpoch, status = status.ToString(), detail });

        try
        {
            using var response = await http.SendAsync(request, cancellationToken);
            if (response.StatusCode is HttpStatusCode.OK)
            {
                return true;
            }

            logger.LogWarning(
                "Reporting cleanup {Status} for run {RunId} answered {StatusCode}; the step is not recorded and will be retried.",
                status,
                runId,
                (int)response.StatusCode);
            return false;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Control Plane unreachable while reporting cleanup for run {RunId}.", runId);
            return false;
        }
    }

    public async Task<IReadOnlyList<WorkspaceCleanupWork>> PendingCleanupAsync(CancellationToken cancellationToken)
    {
        using var request = CreateRequest(
            HttpMethod.Get,
            $"/v1/workers/{Uri.EscapeDataString(options.WorkerId)}/cleanup");

        try
        {
            using var response = await http.SendAsync(request, cancellationToken);
            if (response.StatusCode is not HttpStatusCode.OK)
            {
                logger.LogWarning("Listing cleanup work answered {StatusCode}; deleting nothing this pass.", (int)response.StatusCode);
                return [];
            }

            var body = await response.Content.ReadFromJsonAsync<PendingCleanupBody>(Json, cancellationToken);
            return body?.Runs is null
                ? []
                : [.. body.Runs.Select(r => new WorkspaceCleanupWork(r.RunId, r.AttemptId, r.WorkspaceId, r.LeaseEpoch))];
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or NotSupportedException && !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Control Plane unreachable while listing cleanup work; deleting nothing this pass.");
            return [];
        }
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string path)
    {
        var request = new HttpRequestMessage(method, EndpointUrl.Resolve(options.BaseUrl!, path.TrimStart('/')));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.Token);
        return request;
    }

    private sealed record PendingCleanupBody(IReadOnlyList<PendingCleanupRun>? Runs);

    private sealed record PendingCleanupRun(long RunId, string AttemptId, string WorkspaceId, long LeaseEpoch);
}
