using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.Shared;
using Microsoft.Extensions.Logging;

namespace ForgeFleet.ControlPlaneClients;

/// <summary>
/// The Supervisor's report that the adapter's session for a leased run ended. The report is fenced by the lease
/// epoch: a run a later holder superseded is refused rather than moved, because the outcome is this holder's
/// observation and the state change is the platform's. SPEC §11.2, §11.3, §11.4.
/// </summary>
/// <remarks>
/// Idempotence is the Control Plane's, not this client's: reporting the same result twice is accepted and appends
/// no second event, so a Supervisor that retried after an unconfirmed answer cannot double-finish the run.
/// </remarks>
public sealed class ControlPlaneRunFinishClient(
    HttpClient http,
    WorkerControlPlaneOptions options,
    ILogger<ControlPlaneRunFinishClient> logger) : IRunFinishClient
{
    public async Task<RunFinishOutcome> ReportFinishedAsync(
        WorkerLease lease,
        AgentRunOutcome outcome,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(lease);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(lease.RunId);

        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            EndpointUrl.Resolve(
                options.BaseUrl!,
                $"v1/workers/{Uri.EscapeDataString(options.WorkerId)}/runs/{lease.RunId.ToString(CultureInfo.InvariantCulture)}/finished"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.Token);
        request.Content = JsonContent.Create(new
        {
            leaseId = lease.LeaseId,
            leaseEpoch = lease.LeaseEpoch,
            outcome = outcome.ToString(),
        });

        try
        {
            using var response = await http.SendAsync(request, cancellationToken);

            if (response.StatusCode == HttpStatusCode.OK)
            {
                return RunFinishOutcome.Accepted;
            }

            if (response.StatusCode == HttpStatusCode.Conflict)
            {
                logger.LogWarning(
                    "Run finish report for run {RunId} was refused; this worker no longer holds it, or the platform already ended it.",
                    lease.RunId);
                return RunFinishOutcome.Fenced;
            }

            logger.LogWarning("Run finish report answered {StatusCode}.", (int)response.StatusCode);
            return RunFinishOutcome.Unavailable;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Control Plane unreachable while reporting run {RunId} finished.", lease.RunId);
            return RunFinishOutcome.Unavailable;
        }
    }
}
