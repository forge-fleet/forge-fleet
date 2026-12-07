using ForgeFleet.Contracts.Llm;

namespace ForgeFleet.LlmGateway;

/// <summary>
/// One admitted request: the claim that holds its concurrency slot and recorded its reservation,
/// and the heartbeat that keeps the claim alive. It owns the claim rather than borrowing the
/// service, so releasing or charging the reservation happens on an explicit path instead of in a
/// <c>finally</c> a reader has to hold in their head while following the happy path.
/// SPEC §15.2, ADR-0012, ADR-0015, ADR-0016.
/// </summary>
/// <remarks>
/// A request ends one of three ways, and only one of them returns budget.
/// <list type="bullet">
/// <item><b>Settle</b> — the provider answered; the ledger is reconciled against observed usage.</item>
/// <item><b>Charge</b> — the provider was handed the request but the outcome is a cancel, a
/// transport failure, or an unexpected error; the reservation is spent because it is the only
/// evidence of cost.</item>
/// <item><b>Release</b> — the request never reached the provider, so its reservation is unused.</item>
/// </list>
/// The scope tracks whether the request was forwarded so disposal can never release as unused a
/// request that may have been billed. A claim that was already settled or charged removed its row,
/// so the release path finds nothing and cannot return budget twice. A claim whose lease lapses
/// while the request is still running keeps its reservation until a longer hold passes, so the
/// settle or charge on that path still finds a row and charges it. SPEC LLM-03, LLM-04,
/// ADR-0015, ADR-0016, ADR-0017.
/// </remarks>
internal sealed class RequestScope : IAsyncDisposable
{
    private readonly IGrantStore _grants;
    private readonly IUsageRecorder _usage;
    private readonly TimeProvider _time;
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
        _time = time;
        Request = request;

        _heartbeat = RunHeartbeatAsync(
            grants, time, heartbeatInterval, request.TokenHash, request.ClaimId, _heartbeatCancellation.Token);
    }

    /// <summary>The admitted request whose claim and reservation this scope owns.</summary>
    public ScopedRequest Request { get; }

    /// <summary>
    /// True once the request has been handed to the provider. From that moment the reservation is
    /// the only evidence of cost, so disposal must charge it rather than return it as unused.
    /// SPEC LLM-04, ADR-0016.
    /// </summary>
    internal bool Forwarded { get; private set; }

    /// <summary>True once the claim's budget was settled or charged, so disposal adds nothing.</summary>
    internal bool OutcomeRecorded { get; private set; }

    /// <summary>
    /// Marks the request as handed to the provider. Called immediately before the provider call, so
    /// disposal can never treat a request that may have been billed as unused.
    /// </summary>
    internal void MarkForwarded()
    {
        Forwarded = true;
    }

    /// <summary>
    /// Applies one budget outcome to the claim's ledger and records the metered outcome in one step,
    /// releasing the claim. Every terminal path — a completed answer, a provider failure, a client
    /// disconnect, or a truncated stream — is the same shape, so no path can release a reservation
    /// that the provider may have billed, and no path can settle twice. SPEC §15.2, LLM-03,
    /// LLM-04, ADR-0016.
    /// </summary>
    /// <param name="outcome">How the request ended, and the usage the provider reported for it.</param>
    /// <param name="recordedAt">
    /// The instant the outcome was observed. Supplied by the caller rather than read from a wall
    /// clock here so the metered time agrees with the same <see cref="TimeProvider"/> the lease and
    /// budget use, and a test clock yields a deterministic record.
    /// </param>
    internal async Task CompleteAsync(RequestOutcome outcome, DateTimeOffset recordedAt)
    {
        // The store owns which counters move: settle reconciles the reservation against the report,
        // charge spends it. The scope never re-derives either rule. SPEC §15.2, ADR-0016.
        if (outcome is RequestOutcome.Settled settled)
        {
            await _grants
                .SettleAsync(
                    Request.TokenHash,
                    Request.ClaimId,
                    settled.ActualInputTokens,
                    settled.ActualOutputTokens,
                    CancellationToken.None)
                .ConfigureAwait(false);
        }
        else
        {
            await _grants
                .ChargeReservedAsync(Request.TokenHash, Request.ClaimId, CancellationToken.None)
                .ConfigureAwait(false);
        }

        OutcomeRecorded = true;

        await _usage
            .RecordAsync(
                Request.Context.ToRecord(
                    outcome.Status,
                    outcome.InputTokens,
                    outcome.OutputTokens,
                    outcome.UsageEstimated,
                    recordedAt),
                CancellationToken.None)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Charges the full reservation and records the metered outcome, for a call the provider was
    /// already given but whose result is unknown — a client disconnect or a transport failure.
    /// Dropping a connection does not prove the provider stopped billing, so the reservation is
    /// spent rather than returned. It is charged as actual usage, not unknown: the reserved input
    /// estimate plus the output cap is the known worst case, whereas unknown means the provider said
    /// nothing. SPEC LLM-03, LLM-04, ADR-0016.
    /// </summary>
    internal Task ChargeReservedAsync(ModelRequestStatus status, DateTimeOffset recordedAt) =>
        CompleteAsync(RequestOutcome.Charge(Request, status), recordedAt);

    public async ValueTask DisposeAsync()
    {
        // Stop renewing before releasing: a beat that lands after the delete would be a no-op
        // anyway, but cancelling first keeps the two from interleaving needlessly.
        await _heartbeatCancellation.CancelAsync().ConfigureAwait(false);
        await _heartbeat.ConfigureAwait(false);

        // The outcome decides what happens to the reservation, and the three outcomes are distinct.
        // Settle and charge already removed the claim row, so they are done. A request that was
        // handed to the provider but reached neither — an unforeseen exception between forwarding
        // and reconciliation — is charged the reservation, because it must never be treated as
        // unused. Only a request that never reached the provider is released as unused here.
        // SPEC §15.2, LLM-04, ADR-0015, ADR-0016.
        if (Forwarded && !OutcomeRecorded)
        {
            await ChargeReservedAsync(ModelRequestStatus.ProviderError, _time.GetUtcNow()).ConfigureAwait(false);
        }
        else
        {
            await _grants
                .EndRequestAsync(Request.TokenHash, Request.ClaimId, CancellationToken.None)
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
                // nothing left to extend. The request itself still runs and is still metered: its
                // reservation is held past the lease deadline (ADR-0017), so the settle or charge
                // that follows still finds its row and charges it rather than returning it.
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
