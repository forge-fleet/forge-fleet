using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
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

    /// <summary>
    /// Handles one chat-completions call. <paramref name="authorization"/> is the raw header;
    /// the token is hashed for lookup and never compared, echoed, or logged in clear.
    /// </summary>
    public async Task<GatewayOutcome> CompleteAsync(
        string? authorization,
        string requestBody,
        CancellationToken cancellationToken)
    {
        var requestId = $"req-{Guid.NewGuid():n}";
        var started = Stopwatch.GetTimestamp();

        if (!AttemptToken.TryReadBearer(authorization, out var token))
        {
            return GatewayOutcome.Refused(
                StatusCodes.Status401Unauthorized,
                "An attempt token is required. Agents never hold the upstream provider key.",
                ModelAccessDenial.TokenUnknown,
                requestId);
        }

        var tokenHash = AttemptToken.Hash(token);
        var snapshot = await grants.FindAsync(tokenHash, cancellationToken).ConfigureAwait(false);
        if (snapshot is null)
        {
            return GatewayOutcome.Refused(
                StatusCodes.Status401Unauthorized,
                "The attempt token is unknown.",
                ModelAccessDenial.TokenUnknown,
                requestId);
        }

        if (!TryPrepareRequest(requestBody, out var model, out var maxOutputTokens, out var body))
        {
            return GatewayOutcome.Refused(
                StatusCodes.Status400BadRequest,
                "The request body must be a JSON object with a 'model' string.",
                ModelAccessDenial.ModelNotAllowed,
                requestId);
        }

        var context = new RequestContext(snapshot.Grant.AttemptId, requestId, model, started);

        var now = time.GetUtcNow();

        // The model allowlist is a policy question the store cannot answer, so it is checked first
        // and never consumes a request slot. SPEC §16.3.
        var policy = snapshot.Grant.Evaluate(model, now, snapshot.RequestsUsed, snapshot.InFlight.LiveCountAt(now));
        var claim = policy.IsAllowed
            ? await grants.TryBeginRequestAsync(tokenHash, now, cancellationToken).ConfigureAwait(false)
            : RequestClaim.Deny(policy.Denial);

        if (!claim.IsAllowed)
        {
            Record(context, ModelRequestStatus.Denied, 0, 0, usageEstimated: false, now);
            return GatewayOutcome.Refused(
                StatusFor(claim.Denial),
                DetailFor(claim.Denial),
                claim.Denial,
                requestId);
        }

        var claimId = claim.ClaimId!;

        var reservedInput = TokenEstimator.EstimateInputTokens(requestBody);
        var reservedOutput = maxOutputTokens;
        var settled = false;

        // Keep the claim's lease alive for as long as the request actually runs, so a provider call
        // that takes longer than one lease window is not treated as abandoned. The heartbeat is
        // cancelled before the release in the finally below. SPEC §15.2, ADR-0012.
        using var heartbeatCancellation = new CancellationTokenSource();
        var heartbeat = RunHeartbeatAsync(tokenHash, claimId, heartbeatCancellation.Token);

        try
        {
            // Reserve before forwarding: input estimate plus the output cap we are about to
            // request. Ordinary requests cannot touch the finalization reserve. SPEC LLM-02, §15.2.
            var reservation = await grants
                .TryReserveAsync(tokenHash, reservedInput, reservedOutput, cancellationToken)
                .ConfigureAwait(false);

            if (!reservation.IsAllowed)
            {
                Record(context, ModelRequestStatus.Denied, 0, 0, usageEstimated: false, now);
                return GatewayOutcome.Refused(
                    StatusCodes.Status429TooManyRequests,
                    "The run budget cannot absorb this request.",
                    ModelAccessDenial.BudgetExhausted,
                    requestId);
            }

            var providerRequest = new ProviderRequest { Body = body };

            ProviderResponse response;
            try
            {
                response = await provider
                    .CompleteAsync(providerRequest, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Dropping the connection does not prove the provider stopped billing, so the
                // full reservation is held rather than released. Settling cannot use the cancelled
                // token, or the accounting would never be written. SPEC LLM-04.
                await SettleAsync(tokenHash, reservedInput, reservedOutput, null, null, CancellationToken.None)
                    .ConfigureAwait(false);
                settled = true;

                Record(
                    context,
                    ModelRequestStatus.Cancelled,
                    reservedInput,
                    reservedOutput,
                    usageEstimated: true,
                    time.GetUtcNow());
                throw;
            }
            catch (HttpRequestException)
            {
                // Unknown outcome upstream: hold the reservation, never assume it was free.
                await SettleAsync(tokenHash, reservedInput, reservedOutput, null, null, CancellationToken.None)
                    .ConfigureAwait(false);
                settled = true;

                Record(
                    context,
                    ModelRequestStatus.ProviderError,
                    reservedInput,
                    reservedOutput,
                    usageEstimated: true,
                    time.GetUtcNow());
                return GatewayOutcome.Refused(
                    StatusCodes.Status502BadGateway,
                    "The model provider could not be reached.",
                    ModelAccessDenial.None,
                    requestId);
            }

            var usageKnown = response.Usage?.PromptTokens is not null
                && response.Usage.CompletionTokens is not null;

            await SettleAsync(
                tokenHash,
                reservedInput,
                reservedOutput,
                response.Usage?.PromptTokens,
                response.Usage?.CompletionTokens,
                cancellationToken).ConfigureAwait(false);
            settled = true;

            Record(
                context,
                response.IsSuccess ? ModelRequestStatus.Succeeded : ModelRequestStatus.ProviderError,
                response.Usage?.PromptTokens ?? reservedInput,
                response.Usage?.CompletionTokens ?? reservedOutput,
                !usageKnown,
                time.GetUtcNow());

            return GatewayOutcome.Forwarded(
                response.StatusCode,
                response.Body,
                requestId) with
            {
                RemainingInputTokens = Math.Max(
                    0,
                    reservation.Next.InputLimit - reservation.Next.CommittedInputTokens),
                RemainingOutputTokens = Math.Max(
                    0,
                    reservation.Next.OutputLimit - reservation.Next.CommittedOutputTokens),
            };
        }
        finally
        {
            // Stop renewing before releasing: a beat that lands after the delete would be a
            // no-op anyway, but cancelling first keeps the two from interleaving needlessly.
            await heartbeatCancellation.CancelAsync().ConfigureAwait(false);
            await heartbeat.ConfigureAwait(false);

            // The slot is released whatever happened. A reservation that was never settled above
            // returns its hold, so an unexpected failure cannot leave budget stuck as spent.
            await grants.EndRequestAsync(tokenHash, claimId, CancellationToken.None).ConfigureAwait(false);

            if (!settled)
            {
                await SettleAsync(tokenHash, reservedInput, reservedOutput, 0, 0, CancellationToken.None)
                    .ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Renews the claim's lease until cancelled. It is a heartbeat, not a reaper: the claim is
    /// already live because the caller holds it, and this only extends it so a request that
    /// outlives one lease window is not mistaken for an abandoned one. SPEC §15.2, ADR-0012.
    /// </summary>
    private async Task RunHeartbeatAsync(string tokenHash, string claimId, CancellationToken cancellationToken)
    {
        var interval = leaseOptions.Value.HeartbeatInterval;
        using var timer = new PeriodicTimer(interval, time);

        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                var renewed = await grants
                    .RenewRequestAsync(tokenHash, claimId, time.GetUtcNow(), cancellationToken)
                    .ConfigureAwait(false);

                // A claim that can no longer be renewed has been expired and possibly re-used, so
                // there is nothing left to extend. Stopping is the conservative choice: the
                // request itself still runs and its result is still metered, but it must not keep
                // renewing a slot it no longer owns.
                if (!renewed)
                {
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown of the heartbeat when the request finishes or fails.
        }
    }

    /// <summary>
    /// Validates the body and overwrites the fields the Gateway owns. The caller's model is
    /// checked against the grant, then replaced by the same value; the output cap is replaced
    /// by the clamped value so a caller cannot ask for unlimited generation. SPEC LLM-02.
    /// </summary>
    private bool TryPrepareRequest(
        string requestBody,
        out string model,
        out int maxOutputTokens,
        out JsonElement body)
    {
        model = string.Empty;
        maxOutputTokens = 0;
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
    /// Reconciles a reservation through the store so the accounting is visible to every instance.
    /// </summary>
    private Task SettleAsync(
        string tokenHash,
        long reservedInputTokens,
        long reservedOutputTokens,
        long? actualInputTokens,
        long? actualOutputTokens,
        CancellationToken cancellationToken) =>
        grants.SettleAsync(
            tokenHash,
            reservedInputTokens,
            reservedOutputTokens,
            actualInputTokens,
            actualOutputTokens,
            cancellationToken);

    private void Record(
        RequestContext context,
        ModelRequestStatus status,
        long inputTokens,
        long outputTokens,
        bool usageEstimated,
        DateTimeOffset recordedAt) =>
        usage.Record(context.ToRecord(status, inputTokens, outputTokens, usageEstimated, recordedAt));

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
