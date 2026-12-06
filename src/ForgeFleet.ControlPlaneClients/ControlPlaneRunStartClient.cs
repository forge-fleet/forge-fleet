using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using ForgeFleet.Shared;
using Microsoft.Extensions.Logging;

namespace ForgeFleet.ControlPlaneClients;

/// <summary>
/// The Supervisor's report that it started the runtime for a leased run, so the Control Plane can move
/// <c>Starting → Running</c>. The report is fenced by the lease epoch: a run a later holder superseded is
/// refused rather than moved, because the transition must be the current holder's observation.
/// SPEC §11.2, §11.3.
/// </summary>
/// <remarks>
/// Idempotence is the Control Plane's, not this client's: reporting twice is accepted and changes nothing the
/// second time, so a Supervisor that retried after an unconfirmed answer cannot double-advance the run.
/// </remarks>
public sealed class ControlPlaneRunStartClient(
    HttpClient http,
    WorkerControlPlaneOptions options,
    ILogger<ControlPlaneRunStartClient> logger) : IRunStartClient
{
    public async Task<RunStartOutcome> ReportRunningAsync(WorkerLease lease, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(lease);

        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            EndpointUrl.Resolve(
                options.BaseUrl!,
                $"v1/workers/{Uri.EscapeDataString(options.WorkerId)}/runs/{lease.RunId.ToString(CultureInfo.InvariantCulture)}/started"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.Token);
        request.Content = JsonContent.Create(new { leaseId = lease.LeaseId, leaseEpoch = lease.LeaseEpoch });

        try
        {
            using var response = await http.SendAsync(request, cancellationToken);

            if (response.StatusCode == HttpStatusCode.OK)
            {
                return RunStartOutcome.Accepted;
            }

            if (response.StatusCode == HttpStatusCode.Conflict)
            {
                logger.LogWarning(
                    "Run start report for run {RunId} was refused; this worker no longer holds the run.",
                    lease.RunId);
                return RunStartOutcome.Fenced;
            }

            logger.LogWarning("Run start report answered {StatusCode}.", (int)response.StatusCode);
            return RunStartOutcome.Unavailable;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Control Plane unreachable while reporting run {RunId} started.", lease.RunId);
            return RunStartOutcome.Unavailable;
        }
    }
}
