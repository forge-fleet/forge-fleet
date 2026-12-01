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
    /// reservation is returned when its lease expires instead of being lost. Two instances calling
    /// with the same hash cannot both be allowed past the cap. SPEC §15.2, ADR-0012, ADR-0015.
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
    /// Releases a claim's concurrency slot and returns the budget it still held, if any. A claim
    /// already settled or already gone is a no-op, so this is safe on every path including a
    /// cancelled request. Never lowers the request count. SPEC §15.2, ADR-0015.
    /// </summary>
    Task EndRequestAsync(string tokenHash, string claimId, CancellationToken cancellationToken);

    /// <summary>
    /// Reconciles the reservation recorded on the claim with what the provider reported, and
    /// releases the claim. The reserved amounts come from the claim row, never from the caller, so a
    /// settled request can never be released a second time by expiry. A null observation is
    /// recorded as unknown spend, which is why this takes nullable values rather than a bool.
    /// SPEC §15.2, LLM-03, ADR-0015.
    /// </summary>
    Task SettleAsync(
        string tokenHash,
        string claimId,
        long? actualInputTokens,
        long? actualOutputTokens,
        CancellationToken cancellationToken);

    /// <summary>
    /// Withdraws every live grant for an attempt and reports whether one was still usable.
    /// Revocation must work regardless of agent state and regardless of which instance serves it.
    /// SPEC LLM-04.
    /// </summary>
    Task<bool> RevokeAsync(string attemptId, DateTimeOffset revokedAt, CancellationToken cancellationToken);
}
