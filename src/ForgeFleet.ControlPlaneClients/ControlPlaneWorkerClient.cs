using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.Shared;
using Microsoft.Extensions.Logging;

namespace ForgeFleet.ControlPlaneClients;

/// <summary>
/// The Worker's outbound client for the registration API: register, heartbeat, deregister. Every
/// transport or protocol failure becomes an outcome the loop can act on, never a guess that the
/// platform knows this worker. SPEC §19, ADR-0025.
/// </summary>
/// <remarks>
/// The worker id is sent only in the path: the Control Plane refuses a path id that is not the token's
/// subject, so this client cannot register under another worker's name even if it tried (SEC-06,
/// ADR-0025). The channel is the Development bearer token (ADR-0003).
/// </remarks>
public sealed class ControlPlaneWorkerClient(
    HttpClient http,
    WorkerControlPlaneOptions options,
    ILogger<ControlPlaneWorkerClient> logger) : IWorkerClient
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<RegistrationResult> RegisterAsync(
        WorkerState state,
        CancellationToken cancellationToken)
    {
        using var request = CreateRequest(HttpMethod.Put, $"/v1/workers/{Uri.EscapeDataString(options.WorkerId)}");
        request.Content = JsonContent.Create(new
        {
            state = state.ToString(),
            capabilities = options.Capabilities,
            egressPolicyRevision = (long?)null,
        });

        try
        {
            using var response = await http.SendAsync(request, cancellationToken);

            // 201 on first registration and 200 on a refresh are both success: a restart reuses the
            // row rather than creating a second worker. The body still says what state the platform
            // assigns, because a refresh cannot clear a platform Unready. SPEC §10, ADR-0025.
            if (response.StatusCode is HttpStatusCode.Created or HttpStatusCode.OK)
            {
                var body = await response.Content.ReadFromJsonAsync<WorkerBody>(Json, cancellationToken);

                // A 2xx body must name a state the worker understands. An absent or unknown value is
                // not "ready by default" — that would turn a protocol error, or a state this client
                // version cannot read, into permission to claim. Refused instead. SPEC §16.3, ADR-0025.
                if (ParseState(body?.State) is not { } assigned)
                {
                    logger.LogWarning(
                        "Registration was accepted with a state this worker cannot interpret; taking no work.");
                    return RegistrationResult.Refused;
                }

                return new RegistrationResult(WorkerRegistrationOutcome.Registered, assigned);
            }

            logger.LogWarning("Worker registration answered {StatusCode}; refusing to start.", (int)response.StatusCode);
            return RegistrationResult.Refused;
        }
        // A malformed 2xx body is a protocol failure too: an unreadable JSON shape (a numeric state) or
        // a non-JSON content type (a proxy's HTML error page) must become a refusal, not an exception
        // that faults the loop. SPEC §16.3, ADR-0025.
        catch (Exception ex) when (IsTransportFailure(ex, cancellationToken))
        {
            logger.LogWarning(ex, "Control Plane unreachable or unreadable while registering; refusing to start.");
            return RegistrationResult.Refused;
        }
    }

    public async Task<WorkerState?> HeartbeatAsync(CancellationToken cancellationToken)
    {
        using var request = CreateRequest(
            HttpMethod.Post,
            $"/v1/workers/{Uri.EscapeDataString(options.WorkerId)}/heartbeat");

        try
        {
            using var response = await http.SendAsync(request, cancellationToken);

            if (response.StatusCode != HttpStatusCode.OK)
            {
                // 404 means the platform no longer knows this worker, which is not a transient outage;
                // every other non-success is also "not confirmed". Either way the caller re-registers.
                logger.LogWarning("Worker heartbeat answered {StatusCode}.", (int)response.StatusCode);
                return null;
            }

            var body = await response.Content.ReadFromJsonAsync<WorkerBody>(Json, cancellationToken);
            return body is null ? null : ParseState(body.State);
        }
        catch (Exception ex) when (IsTransportFailure(ex, cancellationToken))
        {
            logger.LogWarning(ex, "Control Plane unreachable or unreadable while heartbeating the registration.");
            return null;
        }
    }

    public async Task<bool> DeregisterAsync(CancellationToken cancellationToken)
    {
        using var request = CreateRequest(HttpMethod.Delete, $"/v1/workers/{Uri.EscapeDataString(options.WorkerId)}");

        try
        {
            // Deregistering is idempotent server-side, so 204 and 404 both mean it is gone. Shutdown
            // passes CancellationToken.None so this still runs while the host is stopping.
            using var response = await http.SendAsync(request, cancellationToken);
            if (response.StatusCode is HttpStatusCode.NoContent or HttpStatusCode.NotFound)
            {
                return true;
            }

            logger.LogWarning("Worker deregistration answered {StatusCode}.", (int)response.StatusCode);
            return false;
        }
        catch (Exception ex) when (IsTransportFailure(ex, cancellationToken) || ex is TaskCanceledException)
        {
            logger.LogWarning(ex, "Control Plane unreachable while deregistering; the registration will age out.");
            return false;
        }
    }

    /// <summary>
    /// A state the Control Plane named. Only the exact names are accepted: the numeric form a
    /// general-purpose enum parse would also allow is a protocol error, not a state, so it becomes
    /// <see langword="null"/> rather than a default the loop might read as readiness. SPEC §16.3.
    /// </summary>
    private static WorkerState? ParseState(string? state) => state switch
    {
        nameof(WorkerState.Ready) => WorkerState.Ready,
        nameof(WorkerState.Draining) => WorkerState.Draining,
        nameof(WorkerState.Unready) => WorkerState.Unready,
        _ => null,
    };

    /// <summary>
    /// Whether a failure is a transport fault or an unreadable response, rather than the caller's own
    /// cancellation. A malformed body throws <see cref="JsonException"/> or
    /// <see cref="NotSupportedException"/> from the deserializer, and both are "the Control Plane did not
    /// answer in a shape this client understands" — a refusal, never a crash. ADR-0025.
    /// </summary>
    private static bool IsTransportFailure(Exception exception, CancellationToken cancellationToken) =>
        exception switch
        {
            JsonException or NotSupportedException => true,
            HttpRequestException => true,
            TaskCanceledException => !cancellationToken.IsCancellationRequested,
            _ => false,
        };

    private HttpRequestMessage CreateRequest(HttpMethod method, string path)
    {
        var request = new HttpRequestMessage(method, EndpointUrl.Resolve(options.BaseUrl!, path.TrimStart('/')));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.Token);
        return request;
    }

    private sealed record WorkerBody(string State);
}
