using ForgeFleet.Contracts.Llm;

namespace ForgeFleet.LlmGateway;

/// <summary>
/// One admitted request: the claim that holds its concurrency slot, the budget it reserved, and the
/// heartbeat that keeps the claim alive. It owns the slot rather than borrowing the service, so the
/// release and the unsettled-reservation release run on every exit path through
/// <see cref="DisposeAsync"/> instead of a <c>finally</c> a reader has to hold in their head while
/// following the happy path. SPEC §15.2, ADR-0012.
/// </summary>
/// <remarks>
/// Disposal order matches the rules: stop renewing, release the claim, then return any reservation
/// that was never settled, so an unexpected failure cannot leave budget stuck as spent. A charge the
/// provider did not reconcile is held and recorded as unknown before disposal — dropping a
/// connection does not prove the provider stopped billing. SPEC LLM-03, LLM-04.
/// </remarks>
internal sealed class RequestScope : IAsyncDisposable
{
    private readonly IGrantStore _grants;
    private readonly IUsageRecorder _usage;
    private readonly CancellationTokenSource _heartbeatCancellation = new();
    private readonly Task _heartbeat;

    internal RequestScope(
        IGrantStore grants,
        IUsageRecorder usage,
        TimeProvider time,
        TimeSpan heartbeatInterval,
        ScopedRequest request)
    {
        _grants = grants;
        _usage = usage;
        Request = request;

        _heartbeat = RunHeartbeatAsync(
            grants, time, heartbeatInterval, request.TokenHash, request.ClaimId, _heartbeatCancellation.Token);
    }

    /// <summary>The admitted request whose claim and reservation this scope owns.</summary>
    public ScopedRequest Request { get; }

    /// <summary>True once actual or unknown usage has been reconciled against the reservation.</summary>
    public bool Settled { get; private set; }

    public void MarkSettled() => Settled = true;

    /// <summary>
    /// Holds the full reservation and records the charge as unknown. Used when the provider outcome
    /// is unknown — a dropped connection or a transport failure — so external spend is never assumed
    /// free. SPEC LLM-03, LLM-04.
    /// </summary>
    /// <param name="recordedAt">
    /// The instant the outcome was observed. Supplied by the caller rather than read from a wall
    /// clock here so the metered time agrees with the same <see cref="TimeProvider"/> the lease and
    /// budget use, and a test clock yields a deterministic record.
    /// </param>
    internal async Task HoldUnreconciledChargeAsync(ModelRequestStatus status, DateTimeOffset recordedAt)
    {
        await _grants
            .SettleAsync(
                Request.TokenHash,
                Request.ReservedInputTokens,
                Request.ReservedOutputTokens,
                null,
                null,
                CancellationToken.None)
            .ConfigureAwait(false);
        MarkSettled();

        await _usage
            .RecordAsync(
                Request.Context.ToRecord(
                    status,
                    Request.ReservedInputTokens,
                    Request.ReservedOutputTokens,
                    usageEstimated: true,
                    recordedAt),
                CancellationToken.None)
            .ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        // Stop renewing before releasing: a beat that lands after the delete would be a no-op
        // anyway, but cancelling first keeps the two from interleaving needlessly.
        await _heartbeatCancellation.CancelAsync().ConfigureAwait(false);
        await _heartbeat.ConfigureAwait(false);

        await _grants
            .EndRequestAsync(Request.TokenHash, Request.ClaimId, CancellationToken.None)
            .ConfigureAwait(false);

        if (!Settled)
        {
            await _grants
                .SettleAsync(
                    Request.TokenHash,
                    Request.ReservedInputTokens,
                    Request.ReservedOutputTokens,
                    0,
                    0,
                    CancellationToken.None)
                .ConfigureAwait(false);
        }

        _heartbeatCancellation.Dispose();
    }

    /// <summary>
    /// Renews the claim's lease until cancelled. It is a heartbeat, not a reaper: the claim is
    /// already live because the caller holds it, and this only extends it so a request that outlives
    /// one lease window is not mistaken for an abandoned one. SPEC §15.2, ADR-0012.
    /// </summary>
    private static async Task RunHeartbeatAsync(
        IGrantStore grants,
        TimeProvider time,
        TimeSpan interval,
        string tokenHash,
        string claimId,
        CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(interval, time);

        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                var renewed = await grants
                    .RenewRequestAsync(tokenHash, claimId, time.GetUtcNow(), cancellationToken)
                    .ConfigureAwait(false);

                // A claim that can no longer be renewed has expired and may be re-used, so there is
                // nothing left to extend. The request itself still runs and is still metered, but it
                // must not keep renewing a slot it no longer owns.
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
}
