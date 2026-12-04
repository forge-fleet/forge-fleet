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

    private DateTimeOffset Now() => time.GetUtcNow();

    /// <summary>
    /// Handles one chat-completions call. <paramref name="authorization"/> is the raw header;
    /// the token is hashed for lookup and never compared, echoed, or logged in clear.
    /// </summary>
    /// <remarks>
    /// Read as three steps: <see cref="AdmitAsync"/> resolves the token and claim, the
    /// <see cref="RequestScope"/> owns every exit-path cleanup, and <see cref="ForwardAsync"/>
    /// handles the provider outcome. The one ordering rule the sequence enforces is that nothing
    /// is forwarded before its budget is reserved. SPEC §15.1, §15.2.
    /// </remarks>
    public async Task<GatewayOutcome> CompleteAsync(
        string? authorization,
        string requestBody,
        CancellationToken cancellationToken)
    {
        var requestId = $"req-{Guid.NewGuid():n}";
        var admission = await AdmitAsync(authorization, requestBody, requestId, cancellationToken)
            .ConfigureAwait(false);

        if (admission is Admission.Refused refused)
        {
            return refused.Outcome;
        }

        var admitted = (Admission.Admitted)admission;
        await using var scope = admitted.Scope;
        var outcome = await ForwardAsync(scope, requestId, cancellationToken).ConfigureAwait(false);

        // Budget the caller still has is safe to report and lets an agent slow down before it is
        // refused. Nothing here identifies the provider or its credential. SPEC LLM-03.
        if (outcome.StatusCode is < 200 or >= 300)
        {
            return outcome;
        }

        var budget = admitted.ReservedState;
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

        if (!TryPrepareRequest(requestBody, out var model, out var maxOutputTokens, out var body))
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
        catch (OperationCanceledException)
        {
            await scope.ChargeReservedAsync(ModelRequestStatus.Cancelled, Now()).ConfigureAwait(false);
            throw;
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

        var usageKnown = response.Usage?.PromptTokens is not null
            && response.Usage.CompletionTokens is not null;

        await SettleAsync(
            scope.Request.TokenHash,
            scope.Request.ClaimId,
            response.Usage?.PromptTokens,
            response.Usage?.CompletionTokens,
            cancellationToken).ConfigureAwait(false);
        scope.MarkOutcomeRecorded();

        await RecordAsync(
            scope.Request.Context,
            response.IsSuccess ? ModelRequestStatus.Succeeded : ModelRequestStatus.ProviderError,
            response.Usage?.PromptTokens ?? scope.Request.ReservedInputTokens,
            response.Usage?.CompletionTokens ?? scope.Request.ReservedOutputTokens,
            !usageKnown,
            Now(),
            CancellationToken.None).ConfigureAwait(false);

        return GatewayOutcome.Forwarded(response.StatusCode, response.Body, requestId);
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
    /// Reconciles a claim's recorded reservation through the store so the accounting is visible to
    /// every instance. The reserved amounts come from the claim row, not from here. SPEC §15.2.
    /// </summary>
    private Task SettleAsync(
        string tokenHash,
        string claimId,
        long? actualInputTokens,
        long? actualOutputTokens,
        CancellationToken cancellationToken) =>
        grants.SettleAsync(
            tokenHash,
            claimId,
            actualInputTokens,
            actualOutputTokens,
            cancellationToken);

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
