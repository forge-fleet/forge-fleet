using System.Net;
using System.Text.Json;
using ForgeFleet.Contracts.Runtime;

namespace ForgeFleet.Supervisor;

/// <summary>The non-secret environment a launched extension needs: its loopback port and the key file to read once.</summary>
internal sealed record PiSteerLaunch(int Port, string KeyFile);

/// <summary>
/// The Pi extension's loopback steering channel. The extension runs inside Pi's process, so this is the only
/// path an <c>Immediate</c> instruction takes; it never writes Pi's stdin and never falls back to the queued RPC
/// command. The presented attempt key is checked against this session's key before a delivery request leaves this
/// process, and the extension repeats the check because it is the process that can act on the message.
/// SPEC §16.3, §16.7, ADR-0043.
/// </summary>
internal sealed class PiSteerChannel
{
    private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };

    private readonly Uri _healthUri;
    private readonly Uri _steerUri;
    private readonly string _key;
    private readonly string _keyHeader;
    private int _reachable;

    /// <summary>
    /// The only constructor is private so a channel cannot be built without the loopback and key checks in
    /// <see cref="Create"/>. S3453 reads a nullable factory return as "never instantiated", but the type is
    /// constructed here and nowhere else; a public constructor would let a caller skip those checks, which is the
    /// property the private one protects. SPEC §16.3, ADR-0043.
    /// </summary>
    [SuppressMessage(
        "Minor Code Smell",
        "S3453:Classes should not have only \"private\" constructors",
        Justification = "The private constructor is the guard: Create is the only path that validates the loopback endpoint and the steer key.")]
    private PiSteerChannel(Uri endpoint, string key, string keyHeader)
    {
        // A trailing slash makes the relative paths append to a configured prefix instead of replacing its last
        // segment. The endpoint has already been checked to have no query or fragment.
        var prefix = endpoint.AbsolutePath.EndsWith(Path.AltDirectorySeparatorChar)
            ? endpoint
            : new Uri(endpoint.ToString() + Path.AltDirectorySeparatorChar, UriKind.Absolute);
        _healthUri = new Uri(prefix, "healthz");
        _steerUri = new Uri(prefix, "steer");
        _key = key;
        _keyHeader = keyHeader;
        Port = endpoint.Port;
    }

    public int Port { get; }

    /// <summary>The key the extension was launched with. Never logged or placed in a response.</summary>
    public string Key => _key;

    public bool IsReachable => Volatile.Read(ref _reachable) != 0;

    /// <summary>
    /// Resolves the opt-in channel for this task. A missing, malformed, or non-loopback endpoint, a malformed key,
    /// or an empty header is a queue-only session, not a refused start: the task can still be worked and only the
    /// immediate mode is unavailable. No value from the key is included in a log message. SPEC §16.3.
    /// </summary>
    public static PiSteerChannel? Create(SupervisorRuntimeOptions options, AgentTask task, ILogger logger)
    {
        if (!options.Steering.Enabled)
        {
            return null;
        }

        // A missing package is not a channel: Pi would not load it, but the adapter would still export the port and
        // key-file path and probe whatever loopback listener happens to answer. Leave the session queue-only before a
        // key file exists. SPEC §16.3, ADR-0043.
        //
        // Over the bridge the extension is Pi's, in the agent container: this host's filesystem has no such path, so
        // checking it here would always be false and steering could never be enabled. The `-e` path is resolved when Pi
        // starts, and a package that is absent there makes Pi refuse the start rather than leaving the session silently
        // queue-only. ADR-0045.
        if (!options.UsesBridge && !PiExtensionPackage.Exists(options.Steering.ExtensionPath))
        {
            logger.LogWarning(
                "Supervisor:Runtime:Steering is enabled but its extension package is missing; immediate steering stays unavailable for this session.");
            return null;
        }

        if (!TryResolveEndpoint(options.Steering.Endpoint, out var endpoint))
        {
            logger.LogWarning(
                "Supervisor:Runtime:Steering is enabled but its endpoint is not a loopback http(s) URL with an explicit port; immediate steering stays unavailable.");
            return null;
        }

        if (string.IsNullOrWhiteSpace(options.Steering.KeyHeader))
        {
            logger.LogWarning(
                "Supervisor:Runtime:Steering:KeyHeader is empty; immediate steering stays unavailable for this session.");
            return null;
        }

        if (!SteerKey.IsWellFormed(task.SteerKey))
        {
            logger.LogWarning(
                "The run has no well-formed steer key; immediate steering stays unavailable for this session.");
            return null;
        }

        return new PiSteerChannel(endpoint, task.SteerKey, options.Steering.KeyHeader);
    }

    /// <summary>
    /// Checks that the pinned extension is listening and accepts this attempt's key. A negative answer is not a
    /// start failure: it chooses the queue-only capability set for this session. The caller owns the timeout.
    /// </summary>
    public async Task<bool> ProbeAsync(CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, _healthUri);
        request.Headers.TryAddWithoutValidation(_keyHeader, _key);

        try
        {
            using var response = await Http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                Interlocked.Exchange(ref _reachable, 0);
                return false;
            }

            var body = await response.Content.ReadFromJsonAsync<HealthReply>(PiRpcJson.SerializerOptions, cancellationToken)
                .ConfigureAwait(false);
            var ok = body is { Ok: true };
            Interlocked.Exchange(ref _reachable, ok ? 1 : 0);
            return ok;
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or NotSupportedException)
        {
            Interlocked.Exchange(ref _reachable, 0);
            return false;
        }
    }

    /// <summary>
    /// Sends one instruction to the extension. The presented key is compared with this session's key first, so a
    /// missing or mismatched key is refused before an HTTP request exists. The extension repeats the comparison for
    /// the request that remains because it is the process that can act on the message; a `401`, transport failure, or
    /// timeout never falls back to Pi's queue. A successful HTTP answer means Pi accepted the message, not that the
    /// agent complied. SPEC §16.3, §12.3.
    /// </summary>
    public async Task<DeliveryResult> SteerAsync(
        string? presentedKey,
        string message,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        if (!SteerKey.Matches(_key, presentedKey))
        {
            return new DeliveryResult(
                DeliveryStatus.Rejected,
                "The attempt's steer key is missing or does not match; the extension was not contacted.",
                RuntimeErrorCodes.SteerKeyRejected);
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, _steerUri)
        {
            Content = JsonContent.Create(new SteerRequest(message), options: PiRpcJson.SerializerOptions),
        };
        request.Headers.TryAddWithoutValidation(_keyHeader, _key);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);

        try
        {
            using var response = await Http.SendAsync(request, deadline.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return new DeliveryResult(
                    DeliveryStatus.Failed,
                    $"The Pi extension channel answered HTTP {(int)response.StatusCode}; the instruction was not acknowledged.",
                    RuntimeErrorCodes.AdapterUnavailable);
            }

            var body = await response.Content.ReadFromJsonAsync<SteerReply>(PiRpcJson.SerializerOptions, deadline.Token)
                .ConfigureAwait(false);
            if (body is not { Accepted: true })
            {
                return new DeliveryResult(
                    DeliveryStatus.Failed,
                    "The Pi extension did not acknowledge the instruction; it may not have reached the session.",
                    RuntimeErrorCodes.AdapterUnavailable);
            }

            return new DeliveryResult(
                DeliveryStatus.Applied,
                "Pi's extension accepted the instruction for the current turn.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new DeliveryResult(
                DeliveryStatus.Failed,
                "The Pi extension channel did not acknowledge the instruction before the steer timeout. The instruction may still be applied.",
                RuntimeErrorCodes.AdapterUnavailable);
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or NotSupportedException)
        {
            return new DeliveryResult(
                DeliveryStatus.Failed,
                $"The Pi extension channel could not be reached: {exception.Message}",
                RuntimeErrorCodes.AdapterUnavailable);
        }
    }

    private static bool TryResolveEndpoint(string? value, out Uri endpoint)
    {
        endpoint = null!;
        if (string.IsNullOrWhiteSpace(value)
            || !Uri.TryCreate(value, UriKind.Absolute, out var parsed)
            || (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps)
            || !parsed.IsLoopback
            || parsed.IsDefaultPort
            || parsed.UserInfo.Length != 0
            || parsed.Query.Length != 0
            || parsed.Fragment.Length != 0)
        {
            return false;
        }

        endpoint = parsed;
        return true;
    }

    private sealed record HealthReply(bool Ok);

    private sealed record SteerRequest(string Message);

    private sealed record SteerReply(bool Accepted);
}
