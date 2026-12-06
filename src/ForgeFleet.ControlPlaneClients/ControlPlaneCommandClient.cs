using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.Shared;
using Microsoft.Extensions.Logging;

namespace ForgeFleet.ControlPlaneClients;

/// <summary>
/// The Worker's outbound client for the command-delivery API: long-poll for what a leased run has, and
/// report back what happened to a command. Every transport or protocol failure becomes an outcome the
/// loop can act on without knowing about HTTP. SPEC §16.4.
/// </summary>
/// <remarks>
/// A <c>409</c> is a <see cref="CommandPullOutcome.Fenced"/> rather than a transient failure: the Control
/// Plane has decided this worker no longer holds the run, and continuing to act on it is the
/// partitioned-worker failure the fence exists to prevent. Every other non-success is
/// <see cref="CommandPullOutcome.Unavailable"/>, which the loop treats as an unconfirmed hold. SPEC §11.3,
/// §19 LC-09.
/// </remarks>
public sealed class ControlPlaneCommandClient(
    HttpClient http,
    WorkerControlPlaneOptions options,
    ILogger<ControlPlaneCommandClient> logger) : ICommandClient
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<CommandPullOutcome> PullAsync(
        WorkerLease lease,
        long afterSequence,
        CancellationToken cancellationToken)
    {
        var path =
            $"/v1/workers/{Uri.EscapeDataString(options.WorkerId)}/runs/{lease.RunId.ToString(CultureInfo.InvariantCulture)}/commands"
            + $"?leaseId={lease.LeaseId.ToString(CultureInfo.InvariantCulture)}&leaseEpoch={lease.LeaseEpoch}&afterSequence={afterSequence}";

        using var request = CreateRequest(HttpMethod.Get, path);

        try
        {
            using var response = await http.SendAsync(request, cancellationToken);

            if (response.StatusCode == HttpStatusCode.Conflict)
            {
                logger.LogWarning(
                    "Command pull for run {RunId} was fenced; this worker no longer holds the run.",
                    lease.RunId);
                return new CommandPullOutcome.Fenced();
            }

            if (response.StatusCode != HttpStatusCode.OK)
            {
                logger.LogWarning("Command pull answered {StatusCode}.", (int)response.StatusCode);
                return new CommandPullOutcome.Unavailable();
            }

            var body = await response.Content.ReadFromJsonAsync<BatchBody>(Json, cancellationToken);

            // An empty batch is a normal answer, so a null body would be a broken contract rather than a
            // quiet idle. Treating it as unavailable keeps the loop from assuming it caught up.
            return body is null
                ? new CommandPullOutcome.Unavailable()
                : new CommandPullOutcome.Pulled(new CommandBatch(
                    [.. body.Commands.Select(c => new WorkerCommand(
                        c.CommandId,
                        c.RunId,
                        c.Sequence,
                        c.Type,
                        c.Attempt,
                        c.FinalizationToken,
                        c.CredentialExpiresAt,
                        c.Mode,
                        c.Message,
                        c.GracePeriodSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : null,
                        c.Actions ?? []))],
                    body.NextSequence,
                    body.HasMore));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Control Plane unreachable while pulling commands for run {RunId}.", lease.RunId);
            return new CommandPullOutcome.Unavailable();
        }
    }

    public async Task<CommandAcknowledgementOutcome> AcknowledgeAsync(
        WorkerLease lease,
        long commandId,
        CommandReport report,
        CancellationToken cancellationToken)
    {
        var path =
            $"/v1/workers/{Uri.EscapeDataString(options.WorkerId)}/runs/{lease.RunId.ToString(CultureInfo.InvariantCulture)}/commands"
            + $"/{commandId.ToString(CultureInfo.InvariantCulture)}/acknowledgement";

        using var request = CreateRequest(HttpMethod.Post, path);
        request.Content = JsonContent.Create(new
        {
            leaseId = lease.LeaseId,
            leaseEpoch = lease.LeaseEpoch,
            status = report.Status.ToString(),
            result = report.Result,
            errorCode = report.ErrorCode,
        });

        try
        {
            using var response = await http.SendAsync(request, cancellationToken);

            if (response.StatusCode == HttpStatusCode.OK)
            {
                return CommandAcknowledgementOutcome.Accepted;
            }

            if (response.StatusCode == HttpStatusCode.Conflict)
            {
                // Either the fence refused it or the row is already past this status. Both mean the
                // worker must not keep reporting on this command; distinguishing a lost lease from a
                // duplicate report is the Control Plane's answer to give, and a duplicate is harmless.
                logger.LogWarning(
                    "Acknowledging command {CommandId} on run {RunId} was refused by the Control Plane.",
                    commandId,
                    lease.RunId);
                return CommandAcknowledgementOutcome.Fenced;
            }

            logger.LogWarning(
                "Acknowledging command {CommandId} answered {StatusCode}.",
                commandId,
                (int)response.StatusCode);
            return CommandAcknowledgementOutcome.Unavailable;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Control Plane unreachable while acknowledging command {CommandId}.", commandId);
            return CommandAcknowledgementOutcome.Unavailable;
        }
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string path)
    {
        var request = new HttpRequestMessage(method, EndpointUrl.Resolve(options.BaseUrl!, path.TrimStart('/')));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.Token);
        return request;
    }

    private sealed record BatchBody(long NextSequence, bool HasMore, IReadOnlyList<CommandBody> Commands);

    private sealed record CommandBody(
        long CommandId,
        long RunId,
        long Sequence,
        AgentCommandType Type,
        int Attempt,
        string? FinalizationToken,
        DateTimeOffset? CredentialExpiresAt,
        DeliveryMode Mode,
        string? Message,
        long? GracePeriodSeconds,
        IReadOnlyList<FinalizationAction>? Actions);
}
