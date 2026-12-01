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
        var requestLimit = Clamp(request.RequestLimit, 1, Policy.RequestsPerAttempt);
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
        };

        // The finalization reserve is a fraction of the attempt ceiling and is unreachable by
        // ordinary requests, so finalization budget exists without a second grant. SPEC §15.2.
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
        };
    }

    /// <summary>
    /// Withdraws every live grant for an attempt ([LLM-04](../../SPEC.md#151-functional-requirements)).
    /// </summary>
    public Task<bool> RevokeAsync(string attemptId, CancellationToken cancellationToken) =>
        grants.RevokeAsync(attemptId, time.GetUtcNow(), cancellationToken);

    private static int Clamp(int? requested, int minimum, int maximum) =>
        Math.Clamp(requested ?? maximum, minimum, maximum);

    private static long Clamp(long? requested, long minimum, long maximum) =>
        Math.Clamp(requested ?? maximum, minimum, maximum);
}
