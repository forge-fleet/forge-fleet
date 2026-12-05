using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.Contracts.Llm;

namespace ForgeFleet.LlmGateway;

/// <summary>
/// The Gateway's grant registry and per-attempt ledger. Every operation that reads and then
/// changes accounting is one atomic step, because a Gateway runs as several instances behind a
/// load balancer: a check in one process and a write in another must not both succeed. That is why
/// there is an interface here — not for substitutability, but because the implementation is a
/// remote store and the atomicity boundary is the store's to define.
/// SPEC §15.2, LLM-01.
/// </summary>
public interface IGrantStore
{
    /// <summary>Registers a minted grant and its starting budget.</summary>
    Task RegisterAsync(ModelAccessGrant grant, RunBudgetState budget, CancellationToken cancellationToken);

    /// <summary>
    /// Loads the grant for a token hash, or null when no such grant exists. A returned grant may
    /// already be expired or revoked; deciding that is the caller's policy step, not the store's.
    /// </summary>
    Task<GrantSnapshot?> FindAsync(string tokenHash, CancellationToken cancellationToken);

    /// <summary>
    /// Claims one request against the grant's request, concurrency and budget caps, atomically. The
    /// returned handle is a lease with an expiry, so a process that dies without releasing it does
    /// not hold the slot forever: the lease simply stops counting. The claim also records the
    /// <paramref name="inputTokens"/> / <paramref name="outputTokens"/> it reserved, so an abandoned
    /// reservation is returned once its claim has lapsed and its hold has passed, instead of being
    /// lost. A lapsed lease stops blocking the concurrency cap immediately, but its reservation is
    /// held longer, because the request behind it may still be running and may still report usage.
    /// Two instances calling with the same hash cannot both be allowed past the cap.
    /// SPEC §15.2, ADR-0012, ADR-0015, ADR-0017.
    /// </summary>
    Task<RequestClaim> TryBeginRequestAsync(
        string tokenHash,
        DateTimeOffset now,
        long inputTokens,
        long outputTokens,
        CancellationToken cancellationToken);

    /// <summary>
    /// Extends a live claim's lease and reports whether it was still live. A claim that has already
    /// expired cannot be renewed, because its slot may belong to another request by now.
    /// SPEC §15.2, ADR-0012.
    /// </summary>
    Task<bool> RenewRequestAsync(string tokenHash, string claimId, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>
    /// Releases a claim's concurrency slot and returns the budget it still held, if any. This is the
    /// <em>unused</em> outcome: it is correct only when the request provably never reached the
    /// provider. A claim that already settled, was charged, or is gone is a no-op, so the call is
    /// safe on every path. Never lowers the request count. SPEC §15.2, ADR-0015.
    /// </summary>
    Task EndRequestAsync(string tokenHash, string claimId, CancellationToken cancellationToken);
    /// <summary>
    /// Reconciles the reservation recorded on the claim with what the provider reported, and
    /// releases the claim. The reserved amounts come from the claim row, never from the caller, so a
    /// settled request can never be released a second time by expiry. A claim whose lease lapsed
    /// while the request was still running is still found here as long as its hold has not passed,
    /// which is what keeps a long request's reported usage from being discarded. A null observation
    /// is recorded as unknown spend, which is why this takes nullable values rather than a bool.
    /// SPEC §15.2, LLM-03, ADR-0015, ADR-0017.
    /// </summary>
    Task SettleAsync(
        string tokenHash,
        string claimId,
        long? actualInputTokens,
        long? actualOutputTokens,
        CancellationToken cancellationToken);

    /// <summary>
    /// Charges the reservation recorded on the claim as spent and releases the claim, for a request
    /// the provider was already handed but whose outcome is not a normal settlement — a client
    /// disconnect or a transport failure. The reserved amounts come from the claim row and are
    /// charged as actual, because the reservation is the only evidence of what the provider may have
    /// billed; it is not returned as unused, and it is not recorded as unknown, because the worst
    /// case is known. A claim whose lease lapsed while the request was still running is still found
    /// here as long as its hold has not passed, so a late cancel is charged rather than dropped.
    /// Settlement, cancellation, and expiry are three different outcomes and only expiry returns
    /// budget. SPEC §15.2, LLM-03, LLM-04, ADR-0016, ADR-0017.
    /// </summary>
    Task ChargeReservedAsync(string tokenHash, string claimId, CancellationToken cancellationToken);

    /// <summary>
    /// Withdraws an attempt's credentials and reports whether one was still usable. Revocation must
    /// work regardless of agent state and regardless of which instance serves it. A null
    /// <paramref name="scope"/> withdraws every credential for the attempt, which is what the hard
    /// limit and the operator ask for; naming a scope withdraws only that credential, which is how
    /// the transition to finalizing ends ordinary access while the finalization token stays usable.
    /// The result distinguishes an unknown attempt from an attempt with nothing live left, so a
    /// "there was nothing to withdraw" answer is not mistaken for a failed revoke.
    /// SPEC LLM-04, §15.2, ADR-0018.
    /// </summary>
    Task<RevokeOutcome> RevokeAsync(
        string attemptId,
        GrantScope? scope,
        DateTimeOffset revokedAt,
        CancellationToken cancellationToken);

    Task<bool> ExtendBudgetAsync(
        string attemptId,
        long inputTokenLimit,
        long outputTokenLimit,
        int requestLimit,
        int maxConcurrentRequests,
        CancellationToken cancellationToken);
}
