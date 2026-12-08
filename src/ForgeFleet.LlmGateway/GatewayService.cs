using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.Contracts.Llm;
using Microsoft.Extensions.Options;

namespace ForgeFleet.LlmGateway;

/// <summary>
/// The policy and metering core of the Gateway, independent of HTTP. Resolving the token,
/// checking the grant, reserving budget, forwarding, then reconciling is one fixed sequence:
/// a caller can never forward without a reservation. SPEC §15.1, §15.2.
/// </summary>
public sealed class GatewayService(
    IGrantStore grants,
    IProviderClient provider,
    IUsageRecorder usage,
    IOptions<ProviderOptions> providerOptions,
    TimeProvider time,
    IOptions<GrantLeaseOptions> leaseOptions)
{
    private ProviderOptions Policy => providerOptions.Value;

    private DateTimeOffset Now() => time.GetUtcNow();

    /// <summary>
    /// Handles one chat-completions call and answers it in the form the caller asked for. Admission
    /// runs before the path is chosen, so a request with no token or over a cap is refused before any
    /// byte of a stream is written, and the token, allowlist, and caps are checked by the same code
    /// on both paths. SPEC §15.2, LLM-01, LLM-04.
    /// </summary>
    /// <returns>
    /// The outcome the caller must translate to HTTP. A streamed success is already committed to
    /// <paramref name="sink"/>; everything else, including a refusal, is a body the caller writes.
    /// </returns>
    public async Task<GatewayOutcome> HandleAsync(
        string? authorization,
        string requestBody,
        IGatewayStreamSink sink,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sink);

        var requestId = $"req-{Guid.NewGuid():n}";
        var admission = await AdmitAsync(authorization, requestBody, requestId, cancellationToken)
            .ConfigureAwait(false);

        if (admission is Admission.Refused refused)
        {
            return refused.Outcome;
        }

        var admitted = (Admission.Admitted)admission;
        await using var scope = admitted.Scope;

        if (!scope.Request.Stream)
        {
            return WithRemainingBudget(
                await ForwardAsync(scope, requestId, cancellationToken).ConfigureAwait(false),
                admitted.ReservedState);
        }

        // Set before anything is written: a committed response cannot gain a header, and these are
        // the same headers the non-streaming path returns.
        sink.SetHeader("X-ForgeFleet-Request-Id", requestId);
        SetRemainingBudgetHeaders(admitted.ReservedState, sink);

        return WithRemainingBudget(
            await ForwardStreamAsync(scope, sink, requestId, cancellationToken).ConfigureAwait(false),
            admitted.ReservedState);
    }

    /// <summary>
    /// Budget the caller still has is safe to report and lets an agent slow down before it is
    /// refused. Nothing here identifies the provider or its credential. SPEC LLM-03.
    /// </summary>
    private static GatewayOutcome WithRemainingBudget(GatewayOutcome outcome, RunBudgetState budget)
    {
        if (outcome.StatusCode is < 200 or >= 300)
        {
            return outcome;
        }

        return outcome with
        {
            RemainingInputTokens = budget.CommittedInputTokens <= budget.InputLimit
                ? budget.InputLimit - budget.CommittedInputTokens
                : 0,
            RemainingOutputTokens = budget.CommittedOutputTokens <= budget.OutputLimit
                ? budget.OutputLimit - budget.CommittedOutputTokens
                : 0,
        };
    }

    private static void SetRemainingBudgetHeaders(RunBudgetState budget, IGatewayStreamSink sink)
    {
        var input = budget.CommittedInputTokens <= budget.InputLimit
            ? budget.InputLimit - budget.CommittedInputTokens
            : 0;
        var output = budget.CommittedOutputTokens <= budget.OutputLimit
            ? budget.OutputLimit - budget.CommittedOutputTokens
            : 0;

        sink.SetHeader("X-ForgeFleet-Remaining-Input-Tokens", input.ToString(CultureInfo.InvariantCulture));
        sink.SetHeader("X-ForgeFleet-Remaining-Output-Tokens", output.ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// Everything that must happen before forwarding: read the token, load the grant, validate the
    /// body, apply the model allowlist, take a concurrency slot, and reserve budget. Each check is a
    /// full stop, so a refused request never reserves, claims, or forwards. SPEC §15.2, LLM-01,
    /// LLM-02, §16.3.
    /// </summary>
    private async Task<Admission> AdmitAsync(
        string? authorization,
        string requestBody,
        string requestId,
        CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();

        if (!AttemptToken.TryReadBearer(authorization, out var token))
        {
            return new Admission.Refused(GatewayOutcome.Refused(
                StatusCodes.Status401Unauthorized,
                "An attempt token is required. Agents never hold the upstream provider key.",
                ModelAccessDenial.TokenUnknown,
                requestId));
        }

        var tokenHash = AttemptToken.Hash(token);
        var snapshot = await grants.FindAsync(tokenHash, cancellationToken).ConfigureAwait(false);
        if (snapshot is null)
        {
            return new Admission.Refused(GatewayOutcome.Refused(
                StatusCodes.Status401Unauthorized,
                "The attempt token is unknown.",
                ModelAccessDenial.TokenUnknown,
                requestId));
        }

        if (!TryPrepareRequest(requestBody, out var model, out var maxOutputTokens, out var stream, out var body))
        {
            return new Admission.Refused(GatewayOutcome.Refused(
                StatusCodes.Status400BadRequest,
                "The request body must be a JSON object with a 'model' string.",
                ModelAccessDenial.ModelNotAllowed,
                requestId));
        }

        var context = new RequestContext(snapshot.Grant.AttemptId, requestId, model, started);
        var now = Now();

        // The model allowlist is a policy question the store cannot answer, so it is checked here
        // and never consumes a request slot. The request counter is the credential's own, because
        // the attempt has two credentials over one ledger and a finalizing run must still be able
        // to spend its finalization allowance after ordinary work exhausted the ordinary one. The
        // store re-checks both the credential's cap and the attempt-wide ceiling under its lock.
        // SPEC §15.2, §16.3, ADR-0019.
        var policy = snapshot.Grant.Evaluate(
            model,
            now,
            snapshot.CredentialRequestsUsed,
            snapshot.InFlight.LiveCountAt(now));
        if (!policy.IsAllowed)
        {
            await RecordAsync(context, ModelRequestStatus.Denied, 0, 0, usageEstimated: false, now, cancellationToken)
                .ConfigureAwait(false);
            return new Admission.Refused(GatewayOutcome.Refused(
                StatusFor(policy.Denial),
                DetailFor(policy.Denial),
                policy.Denial,
                requestId));
        }

        // Claiming takes the request, concurrency and budget caps in one transaction, so the claim
        // owns both its slot and the reservation it recorded. That is what lets a crashed request's
        // budget be returned when its lease expires, exactly as its concurrency slot already is.
        // SPEC §15.2, ADR-0012, ADR-0015.
        var reservedInput = TokenEstimator.EstimateInputTokens(requestBody);
        var reservedOutput = maxOutputTokens;
        var claim = await grants
            .TryBeginRequestAsync(tokenHash, now, reservedInput, reservedOutput, cancellationToken)
            .ConfigureAwait(false);

        if (!claim.IsAllowed)
        {
            await RecordAsync(context, ModelRequestStatus.Denied, 0, 0, usageEstimated: false, now, cancellationToken)
                .ConfigureAwait(false);
            return new Admission.Refused(GatewayOutcome.Refused(
                StatusFor(claim.Denial),
                DetailFor(claim.Denial),
                claim.Denial,
                requestId));
        }

        // The scope owns the claim from here. Until the provider is called, disposal is the unused
        // path: it releases the slot and returns the reservation. Once forwarded, the outcome is one
        // of settle, charge, or (if the process is lost) expiry — never a silent return.
        // SPEC §15.2, ADR-0015, ADR-0016.
        var scope = new RequestScope(
            grants,
            usage,
            time,
            leaseOptions.Value.HeartbeatInterval,
            new ScopedRequest(
                tokenHash,
                claim.ClaimId!,
                context,
                body,
                stream,
                reservedInput,
                reservedOutput));

        return new Admission.Admitted(scope, claim.ReservedState);
    }

    /// <summary>
    /// Forwards an admitted request and reconciles the outcome. A cancelled call or a transport
    /// failure has already been handed to the provider, so its reservation is charged as spent
    /// rather than returned; success settles against the provider's reported usage or the reserved
    /// amount. SPEC LLM-02, LLM-03, LLM-04, ADR-0016.
    /// </summary>
    private async Task<GatewayOutcome> ForwardAsync(
        RequestScope scope,
        string requestId,
        CancellationToken cancellationToken)
    {
        ProviderResponse response;
        // From here the provider has been handed the request, so the reservation must never be
        // returned as unused. Marking it before the call also covers an exception the switch below
        // does not name: disposal charges rather than releases. SPEC LLM-04, ADR-0016.
        scope.MarkForwarded();
        try
        {
            response = await provider
                .CompleteAsync(new ProviderRequest { Body = scope.Request.Body }, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await scope.ChargeReservedAsync(ModelRequestStatus.Cancelled, Now()).ConfigureAwait(false);
            throw;
        }
        catch (OperationCanceledException)
        {
            // The caller is still connected, so this is HttpClient's own timeout: the provider was
            // too slow, which is a provider failure rather than a cancel. SPEC LLM-04, ADR-0016.
            await scope.ChargeReservedAsync(ModelRequestStatus.ProviderError, Now()).ConfigureAwait(false);
            return GatewayOutcome.Refused(
                StatusCodes.Status502BadGateway,
                "The model provider did not answer in time.",
                ModelAccessDenial.None,
                requestId);
        }
        catch (HttpRequestException)
        {
            await scope.ChargeReservedAsync(ModelRequestStatus.ProviderError, Now()).ConfigureAwait(false);
            return GatewayOutcome.Refused(
                StatusCodes.Status502BadGateway,
                "The model provider could not be reached.",
                ModelAccessDenial.None,
                requestId);
        }

        var status = response.IsSuccess
            ? ModelRequestStatus.Succeeded
            : ModelRequestStatus.ProviderError;

        await scope
            .CompleteAsync(
                RequestOutcome.FromUsage(scope.Request, status, response.Usage),
                Now())
            .ConfigureAwait(false);

        return GatewayOutcome.Forwarded(response.StatusCode, response.Body, requestId);
    }

    /// <summary>
    /// Forwards an admitted request as a stream and reconciles it. Three things can happen after the
    /// provider has been handed the request, and each has one correct ending:
    /// <list type="bullet">
    /// <item>the stream ends normally — settle against reported usage, or hold the reservation as
    /// unknown when the provider reported none;</item>
    /// <item>the client disconnects — stop reading, which closes the upstream request, and charge
    /// the reservation;</item>
    /// <item>the provider fails, cuts the stream, or sends nothing — charge the reservation and
    /// truncate the client stream rather than fabricate a completed answer.</item>
    /// </list>
    /// A provider that refuses before streaming is answered as the non-streaming path would. No
    /// event is ever treated as free because its usage is absent. SPEC LLM-02, LLM-03, LLM-04,
    /// ADR-0016.
    /// </summary>
    private async Task<GatewayOutcome> ForwardStreamAsync(
        RequestScope scope,
        IGatewayStreamSink sink,
        string requestId,
        CancellationToken cancellationToken)
    {
        scope.MarkForwarded();

        ProviderStreamResponse stream;
        try
        {
            stream = await provider
                .StreamAsync(
                    new ProviderRequest { Body = scope.Request.Body, Stream = true },
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await scope.ChargeReservedAsync(ModelRequestStatus.Cancelled, Now()).ConfigureAwait(false);
            throw;
        }
        catch (OperationCanceledException)
        {
            await scope.ChargeReservedAsync(ModelRequestStatus.ProviderError, Now()).ConfigureAwait(false);
            return GatewayOutcome.Refused(
                StatusCodes.Status502BadGateway,
                "The model provider did not answer in time.",
                ModelAccessDenial.None,
                requestId);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            // HttpClient usually wraps a failed body read in HttpRequestException, but not always —
            // the stream reader can surface an IOException directly. Either way nothing reached the
            // client yet, so this is a 502 rather than an unhandled 500.
            await scope.ChargeReservedAsync(ModelRequestStatus.ProviderError, Now()).ConfigureAwait(false);
            return GatewayOutcome.Refused(
                StatusCodes.Status502BadGateway,
                "The model provider could not be reached.",
                ModelAccessDenial.None,
                requestId);
        }

        // A provider that refused, or answered with one JSON body instead of a stream, is handled
        // exactly as the non-streaming path handles it, so metering cannot diverge by transport.
        if (stream.NonStreamed is { } nonStreamed)
        {
            var status = nonStreamed.IsSuccess
                ? ModelRequestStatus.Succeeded
                : ModelRequestStatus.ProviderError;

            await scope
                .CompleteAsync(
                    RequestOutcome.FromUsage(scope.Request, status, nonStreamed.Usage),
                    Now())
                .ConfigureAwait(false);

            return GatewayOutcome.Forwarded(nonStreamed.StatusCode, nonStreamed.Body, requestId);
        }

        var started = false;
        ChatCompletionUsage? observedUsage = null;

        // "Broken" is an interrupted read or a client that went away — not a stream that simply
        // ended without the provider's end marker. A provider that closes a complete answer without
        // `[DONE]` must still settle, and its absence of usage is held as unknown (LLM-03), not
        // charged as a failure.
        var broken = false;
        var clientDisconnected = false;

        try
        {
            await using var events = stream.Events.GetAsyncEnumerator(cancellationToken);

            while (true)
            {
                bool moved;
                try
                {
                    moved = await events.MoveNextAsync().ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    clientDisconnected = true;
                    break;
                }
                catch (OperationCanceledException)
                {
                    // HttpClient's timeout also cancels the body read. Nothing about the caller
                    // changed, so the provider failed mid-stream.
                    broken = true;
                    break;
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException)
                {
                    // A truncated or reset response body surfaces from HttpClient as HttpIOException,
                    // which derives from IOException rather than HttpRequestException. Both mean the
                    // provider stopped mid-stream, so both charge and truncate.
                    broken = true;
                    break;
                }

                if (!moved)
                {
                    break;
                }

                var current = events.Current;
                observedUsage = current.Usage ?? observedUsage;

                if (current.IsTruncated)
                {
                    // The body ended mid-event, so it is not a completed answer. The partial frame is
                    // dropped rather than written: half an event would leave the client's parser in a
                    // state it cannot finish.
                    broken = true;
                    break;
                }

                if (!started)
                {
                    // The first event is what commits the response, so a provider that fails before
                    // it still gets an ordinary status rather than a half-started stream.
                    await sink.StartAsync(cancellationToken).ConfigureAwait(false);
                    started = true;
                }

                try
                {
                    await sink.WriteAsync(current.Data, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    clientDisconnected = true;
                    break;
                }
                catch (IOException)
                {
                    clientDisconnected = true;
                    break;
                }

                if (current.IsCompletion)
                {
                    // The provider ended the answer. Stop enumerating so the upstream body is
                    // disposed now rather than whenever the connection happens to close: a
                    // lingering socket would otherwise hold the claim and the heartbeat, and a
                    // reset after the terminator would charge a completed answer.
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            clientDisconnected = true;
        }
        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or IOException)
        {
            broken = true;
        }

        // A disconnect or a broken stream charges, because the provider was handed the request and
        // may have billed for what it produced. Only a stream that ended without error settles
        // against reported usage. SPEC LLM-04, ADR-0016.
        if (clientDisconnected || broken)
        {
            await scope
                .ChargeReservedAsync(
                    clientDisconnected ? ModelRequestStatus.Cancelled : ModelRequestStatus.ProviderError,
                    Now())
                .ConfigureAwait(false);

            if (clientDisconnected)
            {
                throw new OperationCanceledException(cancellationToken);
            }

            if (started)
            {
                sink.Abort();
            }

            return GatewayOutcome.Refused(
                StatusCodes.Status502BadGateway,
                "The model provider stream ended before it completed.",
                ModelAccessDenial.None,
                requestId);
        }

        if (!started)
        {
            // A provider answered 200 with no events at all, so nothing reached the client. It is
            // charged like any other unusable answer rather than settled as an empty success.
            await scope
                .ChargeReservedAsync(ModelRequestStatus.ProviderError, Now())
                .ConfigureAwait(false);

            return GatewayOutcome.Refused(
                StatusCodes.Status502BadGateway,
                "The model provider streamed no events.",
                ModelAccessDenial.None,
                requestId);
        }

        await scope
            .CompleteAsync(
                RequestOutcome.FromUsage(scope.Request, ModelRequestStatus.Succeeded, observedUsage),
                Now())
            .ConfigureAwait(false);

        return GatewayOutcome.Forwarded(StatusCodes.Status200OK, string.Empty, requestId);
    }

    /// <summary>
    /// Validates the body and overwrites the fields the Gateway owns. The caller's model is
    /// checked against the grant, then replaced by the same value; the output cap is replaced
    /// by the clamped value so a caller cannot ask for unlimited generation. The stream flag is
    /// read, refused if it is not a boolean, and rewritten with the value the Gateway acts on, so the
    /// body it forwards cannot disagree with the transport it chose. SPEC LLM-02, LLM-04, §16.3.
    /// </summary>
    private bool TryPrepareRequest(
        string requestBody,
        out string model,
        out int maxOutputTokens,
        out bool stream,
        out JsonElement body)
    {
        model = string.Empty;
        maxOutputTokens = 0;
        stream = false;
        body = default;

        if (string.IsNullOrWhiteSpace(requestBody))
        {
            return false;
        }

        JsonNode? node;
        try
        {
            node = JsonNode.Parse(requestBody);
        }
        catch (JsonException)
        {
            return false;
        }

        if (node is not JsonObject root)
        {
            return false;
        }

        if (root["model"] is not JsonValue modelValue
            || !modelValue.TryGetValue<string>(out var requestedModel)
            || string.IsNullOrWhiteSpace(requestedModel))
        {
            return false;
        }

        model = requestedModel;

        var requestedMax =
            ReadPositiveInt(root, "max_completion_tokens")
            ?? ReadPositiveInt(root, "max_tokens");

        maxOutputTokens = Math.Min(
            requestedMax ?? Policy.DefaultMaxOutputTokens,
            Policy.MaxOutputTokensPerRequest);

        // A `stream` that is present but not a boolean is refused rather than read as false. Quietly
        // answering a streaming client with a JSON body is the substitution SPEC §16.3 forbids, and
        // the provider would have refused the same body. A JSON null reads as absent here, because
        // JsonNode does not distinguish the two — that is the one shape a caller means as "unset".
        if (root["stream"] is { } streamNode)
        {
            if (streamNode is not JsonValue streamValue
                || !streamValue.TryGetValue<bool>(out var requestedStream))
            {
                return false;
            }

            stream = requestedStream;
        }

        // The transport is the Gateway's choice: the provider is told to stream exactly when the
        // Gateway will read a stream, so a caller cannot disagree with the chosen transport.
        root["stream"] = stream;

        // An OpenAI-compatible provider only appends its trailing `usage` event when asked, so a
        // stream without this settles as unknown at the reserved output cap and never returns the
        // unused remainder. Ask for it, and only while streaming: the field is meaningless otherwise
        // and a provider may reject it on a JSON request. SPEC LLM-02, LLM-03.
        if (stream)
        {
            root["stream_options"] = new JsonObject { ["include_usage"] = true };
        }
        else
        {
            root.Remove("stream_options");
        }

        root["model"] = model;
        root.Remove("max_tokens");
        root["max_completion_tokens"] = maxOutputTokens;

        body = JsonSerializer.SerializeToElement(root);
        return true;
    }

    private static int? ReadPositiveInt(JsonObject root, string name) =>
        root[name] is JsonValue value && value.TryGetValue<int>(out var parsed) && parsed > 0
            ? parsed
            : null;

    /// <summary>
    /// Persists one metered record. Recording is best effort with respect to the request outcome:
    /// a write that fails must not turn a forwarded response into an error, and it uses
    /// <see cref="CancellationToken.None"/> on the failure paths so a cancelled request still
    /// leaves its charge recorded. SPEC LLM-05.
    /// </summary>
    private async Task RecordAsync(
        RequestContext context,
        ModelRequestStatus status,
        long inputTokens,
        long outputTokens,
        bool usageEstimated,
        DateTimeOffset recordedAt,
        CancellationToken cancellationToken) =>
        await usage
            .RecordAsync(
                context.ToRecord(status, inputTokens, outputTokens, usageEstimated, recordedAt),
                cancellationToken)
            .ConfigureAwait(false);

    /// <summary>
    /// Maps a denial to a status a caller can act on. A denied token is 401, a policy refusal
    /// is 403, and an exhausted budget is 429 so a client can back off rather than retry blind.
    /// SPEC §16.3.
    /// </summary>
    private static int StatusFor(ModelAccessDenial denial) => denial switch
    {
        ModelAccessDenial.TokenUnknown or ModelAccessDenial.TokenExpired or ModelAccessDenial.TokenRevoked
            => StatusCodes.Status401Unauthorized,
        ModelAccessDenial.ModelNotAllowed => StatusCodes.Status403Forbidden,
        ModelAccessDenial.RequestLimitReached or ModelAccessDenial.ConcurrencyLimitReached
            => StatusCodes.Status429TooManyRequests,
        ModelAccessDenial.BudgetExhausted => StatusCodes.Status429TooManyRequests,
        _ => StatusCodes.Status403Forbidden,
    };

    private static string DetailFor(ModelAccessDenial denial) => denial switch
    {
        ModelAccessDenial.TokenExpired => "The attempt token has expired.",
        ModelAccessDenial.TokenRevoked => "The attempt token has been revoked.",
        ModelAccessDenial.ModelNotAllowed => "The requested model is not in this attempt's allowlist.",
        ModelAccessDenial.RequestLimitReached => "This attempt has used its request allowance.",
        ModelAccessDenial.ConcurrencyLimitReached => "This attempt already has a request in flight.",
        ModelAccessDenial.BudgetExhausted => "The run budget cannot absorb this request.",
        _ => "The request was refused.",
    };
}
