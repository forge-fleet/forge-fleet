using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.Contracts.Llm;
using Microsoft.Extensions.Options;

namespace ForgeFleet.LlmGateway;

/// <summary>
/// Mints, revokes, and reports attempt grants. Policy clamping lives here so the endpoint stays a
/// thin translation layer and a caller can never mint authority it was not given. The service holds
/// no state: every grant it creates is owned by <see cref="IGrantStore"/>, so any instance can mint
/// and any instance can serve the request that follows. SPEC LLM-01, LLM-04.
/// </summary>
public sealed class GrantService(IGrantStore grants, IOptions<GatewayOptions> options, TimeProvider time)
{
    private GatewayOptions Policy => options.Value;

    public async Task<MintGrantResponse> MintAsync(MintGrantRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(request.AttemptId))
        {
            throw new ArgumentException("An attemptId is required.", nameof(request));
        }

        // A requested allowlist is intersected with the Gateway-wide allowlist, so a body cannot
        // grant a model the server does not offer. An empty request means "what the server offers".
        var allowed = request.AllowedModels is { Length: > 0 }
            ? request.AllowedModels.Where(m => Policy.AllowedModels.Contains(m, StringComparer.Ordinal)).ToArray()
            : Policy.AllowedModels;

        if (allowed.Length == 0)
        {
            throw new ArgumentException("The requested models are outside the Gateway allowlist.", nameof(request));
        }

        var ttl = Clamp(request.TtlMinutes, 1, Policy.AttemptTtlMinutes);
        var scope = request.Scope ?? GrantScope.Ordinary;

        // The request allowance belongs to the credential, not to the attempt. An ordinary mint's
        // allowance is the attempt's ordinary cap; a finalization mint's allowance is what
        // finalization may spend, and the store widens the grant row to ordinary + finalization so
        // the attempt still has one ceiling neither credential can exceed. Omitting the number on a
        // finalization mint uses the limited finalization allowance rather than the ordinary maximum,
        // because §15.2 calls it a *limited* finalization scope; asking for a number still takes
        // effect, clamped by server policy. SPEC §15.2, ADR-0019.
        var requestLimit = scope == GrantScope.Finalization
            ? Clamp(request.RequestLimit ?? Policy.FinalizationRequestAllowance, 1, Policy.RequestsPerAttempt)
            : Clamp(request.RequestLimit, 1, Policy.RequestsPerAttempt);
        var concurrency = Clamp(request.MaxConcurrentRequests, 1, Policy.MaxConcurrentRequestsPerAttempt);
        var inputLimit = Clamp(request.InputTokenLimit, 1, Policy.InputTokenLimitPerAttempt);
        var outputLimit = Clamp(request.OutputTokenLimit, 1, Policy.OutputTokenLimitPerAttempt);

        var token = AttemptToken.Create();
        var now = time.GetUtcNow();
        var expiresAt = now.AddMinutes(ttl);

        var grant = new ModelAccessGrant
        {
            AttemptId = request.AttemptId,
            TokenHash = AttemptToken.Hash(token),
            AllowedModels = allowed.ToHashSet(StringComparer.Ordinal),
            ExpiresAt = expiresAt,
            RequestLimit = requestLimit,
            MaxConcurrentRequests = concurrency,
            Scope = scope,
        };

        // The finalization reserve is held back from every ordinary reservation, so an agent's own
        // token cannot spend it. Registering the finalization credential reuses the same grant row,
        // so it spends the same counters and cannot exceed the one overall hard limit; without this
        // the reserve was subtracted from usable budget that no path could ever spend, which failed
        // SPEC §15.2 in the safe-but-stuck direction. ADR-0018. The budget's RequestLimit is the
        // attempt's ceiling: the store recomputes it from the credentials' allowances on every
        // registration, so a finalization mint widens it by exactly its own request allowance.
        // SPEC §15.2, ADR-0019.
        var budget = new RunBudgetState
        {
            InputLimit = inputLimit,
            OutputLimit = outputLimit,
            RequestLimit = requestLimit,
            ReservedFinalizationInput = Math.Min(Policy.FinalizationReserveInput, inputLimit / 10),
            ReservedFinalizationOutput = Math.Min(Policy.FinalizationReserveOutput, outputLimit / 10),
        };

        await grants.RegisterAsync(grant, budget, cancellationToken).ConfigureAwait(false);

        return new MintGrantResponse
        {
            AttemptId = grant.AttemptId,
            Token = token,
            ExpiresAt = expiresAt,
            AllowedModels = allowed,
            RequestLimit = requestLimit,
            MaxConcurrentRequests = concurrency,
            InputTokenLimit = inputLimit,
            OutputTokenLimit = outputLimit,
            Scope = scope,
        };
    }

    /// <summary>
    /// Withdraws an attempt's credentials ([LLM-04](../../SPEC.md#151-functional-requirements)). A
    /// named scope withdraws only that credential, which is how the transition to finalizing ends
    /// ordinary access while leaving the finalization token usable; a null scope withdraws all of
    /// them. SPEC §15.2, ADR-0018.
    /// </summary>
    public Task<RevokeOutcome> RevokeAsync(
        string attemptId,
        GrantScope? scope,
        CancellationToken cancellationToken) =>
        grants.RevokeAsync(attemptId, scope, time.GetUtcNow(), cancellationToken);

    /// <summary>
    /// Raises an attempt's limits, clamped to Gateway policy, and returns the limits actually
    /// enforced. Every value is a ceiling the operator may lower but never raise past policy, exactly
    /// as a mint is clamped; the returned numbers are what the caller must record, so the run metadata
    /// cannot report a ceiling the ledger does not hold. A refusal is a null return (the attempt is
    /// unknown or the requested ceiling is below committed usage). SPEC §15.2.
    /// </summary>
    public async Task<BudgetExtensionResult?> ExtendBudgetAsync(
        string attemptId,
        long inputTokenLimit,
        long outputTokenLimit,
        int requestLimit,
        int maxConcurrentRequests,
        CancellationToken cancellationToken)
    {
        if (maxConcurrentRequests < 1 || maxConcurrentRequests > Policy.MaxConcurrentRequestsPerAttempt)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxConcurrentRequests),
                $"maxConcurrentRequests must be between 1 and {Policy.MaxConcurrentRequestsPerAttempt}.");
        }

        if (inputTokenLimit < 1 || outputTokenLimit < 1 || requestLimit < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(inputTokenLimit),
                "inputTokenLimit, outputTokenLimit, and requestLimit must be positive.");
        }

        var enforced = new BudgetExtensionResult(
            Math.Min(inputTokenLimit, Policy.InputTokenLimitPerAttempt),
            Math.Min(outputTokenLimit, Policy.OutputTokenLimitPerAttempt),
            Math.Min(requestLimit, Policy.RequestsPerAttempt),
            maxConcurrentRequests);

        return await grants.ExtendBudgetAsync(
            attemptId,
            enforced.InputTokenLimit,
            enforced.OutputTokenLimit,
            enforced.RequestLimit,
            enforced.MaxConcurrentRequests,
            cancellationToken).ConfigureAwait(false)
            ? enforced
            : null;
    }

    private static int Clamp(int? requested, int minimum, int maximum) =>
        Math.Clamp(requested ?? maximum, minimum, maximum);

    private static long Clamp(long? requested, long minimum, long maximum) =>
        Math.Clamp(requested ?? maximum, minimum, maximum);
}
