using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.Shared;
using Microsoft.Extensions.Logging;

namespace ForgeFleet.ControlPlaneClients;

/// <summary>
/// The Worker's outbound client for the lease API. It owns exactly the three calls
/// <see cref="WorkerLoop"/> needs and translates every transport or protocol failure into an
/// outcome the loop can act on without knowing about HTTP.
/// </summary>
/// <remarks>
/// Nothing here invents a lease. A call that fails is reported as <see cref="LeaseAcquisition.Unavailable"/>
/// or <see cref="LeaseCallOutcome.Unavailable"/> rather than retried into a guess, because the whole
/// point of the fence is that only the Control Plane can say who holds a run. SPEC §11.3, LC-09.
/// </remarks>
public sealed class ControlPlaneLeaseClient(
    HttpClient http,
    WorkerControlPlaneOptions options,
    ILogger<ControlPlaneLeaseClient> logger) : ILeaseClient
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<LeaseAcquisition> ClaimAsync(CancellationToken cancellationToken)
    {
        using var request = CreateRequest(HttpMethod.Post, $"/v1/workers/{Uri.EscapeDataString(options.WorkerId)}/leases");

        try
        {
            using var response = await http.SendAsync(request, cancellationToken);

            // 204 is the ordinary "nothing to do" answer, so an idle queue is not an error.
            if (response.StatusCode == HttpStatusCode.NoContent)
            {
                return new LeaseAcquisition.NothingAvailable();
            }

            // 409 is the platform's readiness verdict, not an outage: the gate answers a stable reason
            // and a readiness field precisely so the caller can say what happened and recover by
            // re-beating. Every other non-success is a failure to treat as unavailable. SPEC §19, ADR-0025.
            if (response.StatusCode == HttpStatusCode.Conflict)
            {
                var readiness = await ReadReadinessAsync(response, cancellationToken);
                logger.LogWarning(
                    "Claim refused because this worker is {Readiness}; taking no new work until re-registered.",
                    readiness);
                return new LeaseAcquisition.NotReady(readiness);
            }

            if (response.StatusCode != HttpStatusCode.Created)
            {
                logger.LogWarning("Lease claim answered {StatusCode}; taking no work.", (int)response.StatusCode);
                return new LeaseAcquisition.Unavailable();
            }

            var body = await response.Content.ReadFromJsonAsync<LeaseBody>(Json, cancellationToken);
            return body is null
                ? new LeaseAcquisition.Unavailable()
                : new LeaseAcquisition.Acquired(new WorkerLease(
                    body.LeaseId,
                    body.RunId,
                    body.LeaseEpoch,
                    body.ExpiresAt,
                    body.AttemptToken,
                    body.AttemptId,
                    body.TaskId,
                    body.RequirementsRevision,
                    body.RepositoryUrl ?? "",
                    body.Branch ?? "",
                    body.Instruction ?? "",
                    body.InstallationToken,
                    body.InstallationTokenExpiresAt,
                    body.SteerKey));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Control Plane unreachable while claiming a lease; taking no work.");
            return new LeaseAcquisition.Unavailable();
        }
    }

    public async Task<(LeaseCallOutcome Outcome, DateTimeOffset? ExpiresAt)> HeartbeatAsync(
        WorkerLease lease,
        CancellationToken cancellationToken)
    {
        using var request = CreateRequest(
            HttpMethod.Post,
            $"/v1/workers/{Uri.EscapeDataString(options.WorkerId)}/leases/{lease.LeaseId.ToString(CultureInfo.InvariantCulture)}/heartbeat");
        request.Content = JsonContent.Create(new { leaseEpoch = lease.LeaseEpoch });

        try
        {
            using var response = await http.SendAsync(request, cancellationToken);

            if (response.StatusCode == HttpStatusCode.OK)
            {
                var body = await response.Content.ReadFromJsonAsync<LeaseBody>(Json, cancellationToken);
                return (LeaseCallOutcome.Accepted, body?.ExpiresAt);
            }

            if (response.StatusCode == HttpStatusCode.Conflict)
            {
                logger.LogWarning("Lease {LeaseId} was refused by the Control Plane; this worker no longer holds the run.", lease.LeaseId);
                return (LeaseCallOutcome.Fenced, null);
            }

            return (LeaseCallOutcome.Unavailable, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Control Plane unreachable while renewing lease {LeaseId}.", lease.LeaseId);
            return (LeaseCallOutcome.Unavailable, null);
        }
    }

    public async Task<bool> ReleaseAsync(WorkerLease lease, CancellationToken cancellationToken)
    {
        using var request = CreateRequest(
            HttpMethod.Delete,
            $"/v1/workers/{Uri.EscapeDataString(options.WorkerId)}/leases/{lease.LeaseId.ToString(CultureInfo.InvariantCulture)}?leaseEpoch={lease.LeaseEpoch}");

        try
        {
            // Shutdown uses CancellationToken.None, so the release still runs when the host is
            // stopping. A release the Control Plane refuses as fenced needs no retry: the lease is
            // already somebody else's problem and the next claim will pick the run up.
            using var response = await http.SendAsync(request, cancellationToken);
            if (response.StatusCode is HttpStatusCode.NoContent or HttpStatusCode.Conflict or HttpStatusCode.NotFound)
            {
                return true;
            }

            logger.LogWarning("Lease release answered {StatusCode}.", (int)response.StatusCode);
            return false;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            logger.LogWarning(ex, "Control Plane unreachable while releasing lease {LeaseId}; it will lapse instead.", lease.LeaseId);
            return false;
        }
    }

    /// <summary>
    /// The <c>readiness</c> extension of a refusal, or <see cref="WorkerReadiness.NotRegistered"/> when
    /// the body does not carry one this client understands. A body this client cannot read must not
    /// become an outage, and must not become readiness either — an unknown reason is treated as the
    /// closed case, so the worker re-beats and asks again. ADR-0025.
    /// </summary>
    private static async Task<WorkerReadiness> ReadReadinessAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        try
        {
            var problem = await response.Content.ReadFromJsonAsync<ProblemBody>(Json, cancellationToken);
            return problem?.Readiness switch
            {
                nameof(WorkerReadiness.Draining) => WorkerReadiness.Draining,
                nameof(WorkerReadiness.Unready) => WorkerReadiness.Unready,
                nameof(WorkerReadiness.HeartbeatExpired) => WorkerReadiness.HeartbeatExpired,
                _ => WorkerReadiness.NotRegistered,
            };
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or HttpRequestException)
        {
            return WorkerReadiness.NotRegistered;
        }
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string path)
    {
        var request = new HttpRequestMessage(method, EndpointUrl.Resolve(options.BaseUrl!, path.TrimStart('/')));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.Token);
        return request;
    }

    private sealed record LeaseBody(
        long LeaseId,
        long RunId,
        long LeaseEpoch,
        DateTimeOffset ExpiresAt,
        string? AttemptToken,
        string AttemptId,
        long TaskId,
        long RequirementsRevision,
        string? RepositoryUrl,
        string? Branch,
        string? Instruction,
        string? InstallationToken,
        DateTimeOffset? InstallationTokenExpiresAt,
        string? SteerKey);

    private sealed record ProblemBody(string? Reason, string? Readiness);
}
