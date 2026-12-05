using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.Contracts.Llm;
using ForgeFleet.LlmGateway;
using Microsoft.Extensions.Options;

namespace ForgeFleet.LlmGateway.Tests;

/// <summary>
/// The property this file exists for: two Gateway instances sharing one database must agree on the
/// ledger. Each <c>CreateStore()</c> call is a separate store over separate contexts, standing in
/// for a separate process, so a test that passes here would pass behind a load balancer.
/// SPEC §15.2, LLM-01.
/// </summary>
[Collection(PostgresGrantCollection.Name)]
public sealed class PostgresGrantStoreTests(PostgresGrantFixture fixture) : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    public async Task InitializeAsync()
    {
        await fixture.InitializeSchemaAsync();
        await fixture.ResetAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private static ModelAccessGrant Grant(
        string attemptId = "attempt-1",
        int requestLimit = 10,
        int maxConcurrent = 1,
        string? tokenHash = null) => new()
        {
            AttemptId = attemptId,
            TokenHash = tokenHash ?? $"hash-{attemptId}",
            AllowedModels = new HashSet<string>(["model-a"], StringComparer.Ordinal),
            ExpiresAt = Now.AddMinutes(30),
            RequestLimit = requestLimit,
            MaxConcurrentRequests = maxConcurrent,
        };

    private static RunBudgetState Budget(long inputLimit = 10_000, long outputLimit = 10_000) => new()
    {
        InputLimit = inputLimit,
        OutputLimit = outputLimit,
        RequestLimit = 10,
        ReservedFinalizationInput = 1_000,
        ReservedFinalizationOutput = 1_000,
    };

    /// <summary>
    /// A second credential for the same attempt, sharing one grant row and therefore one ledger.
    /// This is the finalization token the operator mints on the transition to finalizing. Its
    /// <paramref name="requestLimit"/> is its own allowance, not the attempt's ceiling: attaching
    /// widens the ceiling by that much, so ordinary and finalization together stay bounded.
    /// SPEC §15.2, ADR-0018, ADR-0019.
    /// </summary>
    private static ModelAccessGrant FinalizationCredential(
        string attemptId = "attempt-1",
        int requestLimit = 5) => new()
        {
            AttemptId = attemptId,
            TokenHash = $"final-{attemptId}",
            AllowedModels = new HashSet<string>(["model-a"], StringComparer.Ordinal),
            ExpiresAt = Now.AddMinutes(30),
            RequestLimit = requestLimit,
            MaxConcurrentRequests = 1,
            Scope = GrantScope.Finalization,
        };

    [Fact]
    public async Task AGrantRegisteredByOneInstance_IsVisibleToAnother()
    {
        var mintingInstance = fixture.CreateStore();
        var servingInstance = fixture.CreateStore();
        var grant = Grant();

        await mintingInstance.RegisterAsync(grant, Budget(), CancellationToken.None);

        var found = await servingInstance.FindAsync(grant.TokenHash, CancellationToken.None);

        Assert.NotNull(found);
        Assert.Equal("attempt-1", found.Grant.AttemptId);
        Assert.Equal(10_000, found.Budget.InputLimit);
    }

    [Fact]
    public async Task TwoInstancesRacingForTheLastConcurrencySlot_OnlyOneWins()
    {
        // This is the bug that in-process state hides: each instance would see its own counter and
        // both would forward, so the attempt runs two concurrent requests against a cap of one.
        var grant = Grant(maxConcurrent: 1);
        await fixture.CreateStore().RegisterAsync(grant, Budget(), CancellationToken.None);

        var instanceA = fixture.CreateStore();
        var instanceB = fixture.CreateStore();

        var results = await Task.WhenAll(
            instanceA.TryBeginRequestAsync(grant.TokenHash, Now, 0, 0, CancellationToken.None),
            instanceB.TryBeginRequestAsync(grant.TokenHash, Now, 0, 0, CancellationToken.None));

        Assert.Single(results, r => r.IsAllowed);
        Assert.Single(results, r => r.Denial == ModelAccessDenial.ConcurrencyLimitReached);

        var snapshot = await fixture.CreateStore().FindAsync(grant.TokenHash, CancellationToken.None);
        Assert.NotNull(snapshot);
        Assert.Equal(1, snapshot.RequestsUsed);
        Assert.Equal(1, snapshot.InFlight.LiveCountAt(Now));
    }

    [Fact]
    public async Task BudgetExtensionUpdatesTheLedgerConcurrencyLimit()
    {
        var store = fixture.CreateStore();
        var grant = Grant(attemptId: "attempt-budget-concurrency", maxConcurrent: 1);
        await store.RegisterAsync(grant, Budget(), CancellationToken.None);

        var extended = await store.ExtendBudgetAsync(
            grant.AttemptId,
            inputTokenLimit: 20_000,
            outputTokenLimit: 20_000,
            requestLimit: 20,
            maxConcurrentRequests: 2,
            CancellationToken.None);

        Assert.True(extended);
        var snapshot = await store.FindAsync(grant.TokenHash, CancellationToken.None);
        Assert.NotNull(snapshot);
        Assert.Equal(2, snapshot.Grant.MaxConcurrentRequests);

        var first = await store.TryBeginRequestAsync(grant.TokenHash, Now, 0, 0, CancellationToken.None);
        var second = await store.TryBeginRequestAsync(grant.TokenHash, Now, 0, 0, CancellationToken.None);
        var third = await store.TryBeginRequestAsync(grant.TokenHash, Now, 0, 0, CancellationToken.None);
        Assert.True(first.IsAllowed);
        Assert.True(second.IsAllowed);
        Assert.Equal(ModelAccessDenial.ConcurrencyLimitReached, third.Denial);
    }

    [Fact]
    public async Task BudgetExtensionClampsTokenAndRequestLimitsToGatewayPolicy()
    {
        // Every value is a ceiling the operator may lower but never raise past policy, exactly as a mint
        // is clamped. Only concurrency is refused; the other three are clamped so this endpoint cannot
        // widen policy the mint path would not. SPEC §15.2.
        var attemptId = "attempt-budget-clamp";
        await fixture.CreateStore().RegisterAsync(Grant(attemptId), Budget(), CancellationToken.None);

        var service = new GrantService(
            fixture.CreateStore(),
            Options.Create(new GatewayOptions
            {
                MaxConcurrentRequestsPerAttempt = 5,
                InputTokenLimitPerAttempt = 500_000,
                OutputTokenLimitPerAttempt = 100_000,
                RequestsPerAttempt = 300,
            }),
            TimeProvider.System);

        var enforced = await service.ExtendBudgetAsync(
            attemptId,
            9_999_999,
            9_999_999,
            9_999_999,
            5,
            CancellationToken.None);

        Assert.NotNull(enforced);
        Assert.Equal(500_000, enforced.InputTokenLimit);
        Assert.Equal(100_000, enforced.OutputTokenLimit);
        Assert.Equal(300, enforced.RequestLimit);

        var snapshot = await fixture.CreateStore().FindAsync(
            Grant(attemptId).TokenHash,
            CancellationToken.None);
        Assert.NotNull(snapshot);
        Assert.Equal(500_000, snapshot.Budget.InputLimit);
        Assert.Equal(100_000, snapshot.Budget.OutputLimit);
        Assert.Equal(300, snapshot.Budget.RequestLimit);
    }

    [Fact]
    public async Task BudgetExtensionRejectsConcurrencyOutsideGatewayPolicy()
    {
        var service = new GrantService(
            fixture.CreateStore(),
            Options.Create(new GatewayOptions { MaxConcurrentRequestsPerAttempt = 2 }),
            TimeProvider.System);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            service.ExtendBudgetAsync("attempt-invalid-concurrency", 10_000, 10_000, 10, 3, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            service.ExtendBudgetAsync("attempt-invalid-concurrency", 10_000, 10_000, 10, 0, CancellationToken.None));
    }

    [Fact]
    public async Task RemintedFinalizationCredentialDoesNotCompoundTheRequestCeiling()
    {
        // A pull that retries after its delivery commit collided mints a second finalization credential.
        // The earlier one is superseded and stops counting, so the attempt-wide request ceiling stays
        // ordinary + one finalization allowance, not ordinary + two. SPEC §15.2, §16.4, ADR-0026.
        var store = fixture.CreateStore();
        var attemptId = "attempt-remint-finalization";
        await store.RegisterAsync(Grant(attemptId, requestLimit: 10), Budget(), CancellationToken.None);

        var first = new ModelAccessGrant
        {
            AttemptId = attemptId,
            TokenHash = "finalization-first",
            AllowedModels = new HashSet<string>(["model-a"], StringComparer.Ordinal),
            ExpiresAt = Now.AddMinutes(30),
            RequestLimit = 4,
            MaxConcurrentRequests = 1,
            Scope = GrantScope.Finalization,
        };
        await store.RegisterAsync(first, Budget(), CancellationToken.None);

        var second = new ModelAccessGrant
        {
            AttemptId = attemptId,
            TokenHash = "finalization-second",
            AllowedModels = new HashSet<string>(["model-a"], StringComparer.Ordinal),
            ExpiresAt = Now.AddMinutes(30),
            RequestLimit = 4,
            MaxConcurrentRequests = 1,
            Scope = GrantScope.Finalization,
        };
        await store.RegisterAsync(second, Budget(), CancellationToken.None);

        var snapshot = await store.FindAsync("hash-attempt-remint-finalization", CancellationToken.None);
        Assert.NotNull(snapshot);
        Assert.Equal(10 + 4, snapshot.Budget.RequestLimit);

        // The first finalization credential is withdrawn; the second still works.
        var firstToken = await store.TryBeginRequestAsync("finalization-first", Now, 0, 0, CancellationToken.None);
        var secondToken = await store.TryBeginRequestAsync("finalization-second", Now, 0, 0, CancellationToken.None);
        Assert.False(firstToken.IsAllowed);
        Assert.True(secondToken.IsAllowed);
    }

    [Fact]
    public async Task FinalizationCredentialAttachesToTheActiveLedgerAfterReclaim()
    {
        var store = fixture.CreateStore();
        var attemptId = "attempt-reclaimed-ledger";
        var previous = Grant(attemptId, tokenHash: "old-ledger");
        await store.RegisterAsync(previous, Budget(), CancellationToken.None);
        Assert.Equal(1, (await store.RevokeAsync(attemptId, scope: null, Now, CancellationToken.None)).RevokedCount);

        var active = Grant(attemptId, tokenHash: "active-ledger");
        await store.RegisterAsync(active, Budget(inputLimit: 7_000), CancellationToken.None);
        var activeSnapshot = await store.FindAsync(active.TokenHash, CancellationToken.None);
        Assert.NotNull(activeSnapshot);
        Assert.Equal("active-ledger", activeSnapshot.Grant.TokenHash);
        var finalization = FinalizationCredential(attemptId);
        await store.RegisterAsync(finalization, Budget(), CancellationToken.None);

        var snapshot = await store.FindAsync(finalization.TokenHash, CancellationToken.None);

        Assert.NotNull(snapshot);
        Assert.Equal(7_000, snapshot.Budget.InputLimit);
    }

    [Fact]
    public async Task TwoInstancesRacingForTheLastRequest_OnlyOneWins()
    {
        var grant = Grant(requestLimit: 1);
        await fixture.CreateStore().RegisterAsync(grant, Budget(), CancellationToken.None);

        var instanceA = fixture.CreateStore();
        var instanceB = fixture.CreateStore();

        var results = await Task.WhenAll(
            instanceA.TryBeginRequestAsync(grant.TokenHash, Now, 0, 0, CancellationToken.None),
            instanceB.TryBeginRequestAsync(grant.TokenHash, Now, 0, 0, CancellationToken.None));

        Assert.Single(results, r => r.IsAllowed);
        Assert.Single(results, r => r.Denial == ModelAccessDenial.RequestLimitReached);
    }

    [Fact]
    public async Task ReservationsFromDifferentInstances_AccumulateInOneLedger()
    {
        var grant = Grant(maxConcurrent: 5);
        await fixture.CreateStore().RegisterAsync(grant, Budget(inputLimit: 10_000), CancellationToken.None);

        var instanceA = fixture.CreateStore();
        var instanceB = fixture.CreateStore();

        var first = await instanceA.TryBeginRequestAsync(grant.TokenHash, Now, 4_000, 1_000, CancellationToken.None);
        var second = await instanceB.TryBeginRequestAsync(grant.TokenHash, Now, 4_000, 1_000, CancellationToken.None);
        var third = await instanceB.TryBeginRequestAsync(grant.TokenHash, Now, 4_000, 1_000, CancellationToken.None);

        Assert.True(first.IsAllowed);
        Assert.True(second.IsAllowed);

        // 8,000 committed of a usable 9,000: a third 4,000 reservation cannot fit.
        Assert.Equal(ModelAccessDenial.BudgetExhausted, third.Denial);

        var snapshot = await fixture.CreateStore().FindAsync(grant.TokenHash, CancellationToken.None);
        Assert.NotNull(snapshot);
        Assert.Equal(8_000, snapshot.Budget.OutstandingInputReservations);
        Assert.Equal(2, snapshot.Budget.OutstandingRequestReservations);
    }

    [Fact]
    public async Task SettlementOnOneInstance_IsSeenByTheNext()
    {
        var grant = Grant(maxConcurrent: 5);
        await fixture.CreateStore().RegisterAsync(grant, Budget(), CancellationToken.None);

        var claim = await fixture.CreateStore()
            .TryBeginRequestAsync(grant.TokenHash, Now, 1_000, 500, CancellationToken.None);
        Assert.True(claim.IsAllowed);
        await fixture.CreateStore().SettleAsync(
            grant.TokenHash, claim.ClaimId!, actualInputTokens: 400, actualOutputTokens: 250, CancellationToken.None);

        var snapshot = await fixture.CreateStore().FindAsync(grant.TokenHash, CancellationToken.None);

        Assert.NotNull(snapshot);
        Assert.Equal(400, snapshot.Budget.ActualInputTokens);
        Assert.Equal(250, snapshot.Budget.ActualOutputTokens);
        Assert.Equal(0, snapshot.Budget.OutstandingInputReservations);
        Assert.Equal(0, snapshot.Budget.OutstandingRequestReservations);
        Assert.False(snapshot.Budget.HasUnknownUsage);
    }

    [Fact]
    public async Task UnknownUsage_IsRecordedAsUnknownRatherThanFree()
    {
        var grant = Grant(maxConcurrent: 5);
        await fixture.CreateStore().RegisterAsync(grant, Budget(), CancellationToken.None);

        var store = fixture.CreateStore();
        var claim = await store.TryBeginRequestAsync(grant.TokenHash, Now, 1_000, 500, CancellationToken.None);
        Assert.True(claim.IsAllowed);
        await store.SettleAsync(grant.TokenHash, claim.ClaimId!, null, null, CancellationToken.None);

        var snapshot = await store.FindAsync(grant.TokenHash, CancellationToken.None);
        Assert.NotNull(snapshot);
        Assert.True(snapshot.Budget.HasUnknownUsage);
        Assert.Equal(1_000, snapshot.Budget.ActualInputTokens);
    }

    [Fact]
    public async Task RevocationOnOneInstance_RefusesTheTokenOnAnother()
    {
        var grant = Grant(attemptId: "attempt-revoke");
        await fixture.CreateStore().RegisterAsync(grant, Budget(), CancellationToken.None);

        var revoked = await fixture.CreateStore().RevokeAsync("attempt-revoke", scope: null, Now, CancellationToken.None);
        Assert.True(revoked.AttemptFound);
        Assert.Equal(1, revoked.RevokedCount);

        var next = await fixture.CreateStore().TryBeginRequestAsync(grant.TokenHash, Now, 0, 0, CancellationToken.None);

        Assert.Equal(ModelAccessDenial.TokenRevoked, next.Denial);
    }

    [Fact]
    public async Task RevokingOneAttempt_LeavesAnotherAttemptAlive()
    {
        await fixture.CreateStore().RegisterAsync(Grant(attemptId: "a-revoke"), Budget(), CancellationToken.None);
        await fixture.CreateStore().RegisterAsync(Grant(attemptId: "a-keep"), Budget(), CancellationToken.None);

        await fixture.CreateStore().RevokeAsync("a-revoke", scope: null, Now, CancellationToken.None);

        var survivor = await fixture.CreateStore()
            .TryBeginRequestAsync("hash-a-keep", Now, 0, 0, CancellationToken.None);

        Assert.True(survivor.IsAllowed);
    }

    [Fact]
    public async Task AClaimWhoseOwnerDied_IsRecoveredOnceItsLeaseExpires()
    {
        // The leak: a claim taken and never released. With no expiry it held the slot forever, so
        // with a cap of one the attempt was refused for the rest of its TTL. Now the slot is a
        // lease: while it is live it blocks, and once it passes it is reclaimed without anyone
        // releasing it.
        var grant = Grant(maxConcurrent: 1);
        await fixture.CreateStore().RegisterAsync(grant, Budget(), CancellationToken.None);
        var lease = new GrantLeaseOptions();

        var abandoned = await fixture.CreateStore()
            .TryBeginRequestAsync(grant.TokenHash, Now, 0, 0, CancellationToken.None);
        Assert.True(abandoned.IsAllowed);

        // The process behind the claim vanished: EndRequestAsync is never called.

        // While the lease is live the slot really is held; recovery is not a race that frees it early.
        var whileLive = await fixture.CreateStore().TryBeginRequestAsync(
            grant.TokenHash,
            Now.Add(lease.LeaseDuration) - TimeSpan.FromSeconds(1),
            0,
            0,
            CancellationToken.None);
        Assert.Equal(ModelAccessDenial.ConcurrencyLimitReached, whileLive.Denial);

        // Once the lease has passed, another instance may claim the slot.
        var recovered = await fixture.CreateStore().TryBeginRequestAsync(
            grant.TokenHash,
            Now + lease.LeaseDuration,
            0,
            0,
            CancellationToken.None);

        Assert.True(recovered.IsAllowed);
    }

    [Fact]
    public async Task AnAbandonedReservation_IsReleasedWhenItsClaimExpires()
    {
        // The bug this exists for: a request reserved budget, then its process died before it could
        // settle. The reservation lived on the grant row with no expiry, so it silently shrank the
        // attempt's usable budget for the rest of its TTL. Now the reservation lives on the claim
        // row and is returned by the prune — but only once the claim is genuinely abandoned, which
        // is a second deadline past its lease. See ALapsedClaim_KeepsItsReservation_SoALateSettle
        // Charged below for the case where the request was still running.
        var grant = Grant(requestLimit: 5, maxConcurrent: 1);
        await fixture.CreateStore().RegisterAsync(grant, Budget(inputLimit: 10_000), CancellationToken.None);
        var lease = new GrantLeaseOptions();

        var abandoned = await fixture.CreateStore()
            .TryBeginRequestAsync(grant.TokenHash, Now, 4_000, 1_000, CancellationToken.None);
        Assert.True(abandoned.IsAllowed);

        // The process behind the claim vanished: neither Settle nor End is ever called. The budget
        // it reserved still counts, which is the conservative direction while the claim is live.
        var before = await fixture.CreateStore().FindAsync(grant.TokenHash, CancellationToken.None);
        Assert.NotNull(before);
        Assert.Equal(4_000, before.Budget.OutstandingInputReservations);
        Assert.Equal(1, before.Budget.OutstandingRequestReservations);

        // Its lease passes: the concurrency slot is reclaimed immediately, because a lapsed claim
        // cannot be renewed and no longer counts. The reservation is not returned yet — the request
        // may still be running and may still settle — which is the fix for issue #15.
        var atLeaseExpiry = Now + lease.LeaseDuration;
        var reclaimedSlot = await fixture.CreateStore()
            .TryBeginRequestAsync(grant.TokenHash, atLeaseExpiry, 4_000, 1_000, CancellationToken.None);
        Assert.True(reclaimedSlot.IsAllowed);
        await fixture.CreateStore()
            .EndRequestAsync(grant.TokenHash, reclaimedSlot.ClaimId!, CancellationToken.None);

        var stillHeld = await fixture.CreateStore().FindAsync(grant.TokenHash, CancellationToken.None);
        Assert.NotNull(stillHeld);
        Assert.Equal(4_000, stillHeld.Budget.OutstandingInputReservations);
        Assert.Equal(1, stillHeld.Budget.OutstandingRequestReservations);

        // Only after the longer hold passes is it presumed abandoned and returned, so a same-size
        // request fits again and the request slot is not permanently consumed.
        var atHoldExpiry = atLeaseExpiry + lease.LapsedHoldDuration;
        var after = await fixture.CreateStore()
            .TryBeginRequestAsync(grant.TokenHash, atHoldExpiry, 4_000, 1_000, CancellationToken.None);
        Assert.True(after.IsAllowed);

        var snapshot = await fixture.CreateStore().FindAsync(grant.TokenHash, CancellationToken.None);
        Assert.NotNull(snapshot);
        // Only the new claim's reservation remains; the abandoned one was released, not doubled.
        Assert.Equal(4_000, snapshot.Budget.OutstandingInputReservations);
        Assert.Equal(1_000, snapshot.Budget.OutstandingOutputReservations);
        Assert.Equal(1, snapshot.Budget.OutstandingRequestReservations);
    }

    [Fact]
    public async Task ALapsedClaim_KeepsItsReservation_SoALateSettleCharges()
    {
        // Issue #15. The heartbeat stopped while the provider call was still running, so the lease
        // passed and a later claim pruned the row. That prune used to return the reservation, and
        // the eventual settle then found nothing and dropped the provider's reported usage — an
        // under-count. The reservation now outlives the lease, so the settle finds a row and charges.
        var grant = Grant(requestLimit: 5, maxConcurrent: 1);
        await fixture.CreateStore().RegisterAsync(grant, Budget(), CancellationToken.None);
        var lease = new GrantLeaseOptions();

        var store = fixture.CreateStore();
        var claim = await store.TryBeginRequestAsync(grant.TokenHash, Now, 4_000, 1_000, CancellationToken.None);
        Assert.True(claim.IsAllowed);

        // The lease lapses and a second claim prunes: the slot is free, the reservation is not.
        var second = await store.TryBeginRequestAsync(
            grant.TokenHash, Now + lease.LeaseDuration, 0, 0, CancellationToken.None);
        Assert.True(second.IsAllowed);
        await store.EndRequestAsync(grant.TokenHash, second.ClaimId!, CancellationToken.None);

        // The still-running request finally answers; its usage must be charged, not discarded.
        await store.SettleAsync(
            grant.TokenHash, claim.ClaimId!, actualInputTokens: 900, actualOutputTokens: 100, CancellationToken.None);

        var snapshot = await store.FindAsync(grant.TokenHash, CancellationToken.None);
        Assert.NotNull(snapshot);
        Assert.Equal(900, snapshot.Budget.ActualInputTokens);
        Assert.Equal(100, snapshot.Budget.ActualOutputTokens);
        Assert.Equal(1, snapshot.Budget.ActualRequests);
        Assert.Equal(0, snapshot.Budget.OutstandingInputReservations);
        Assert.False(snapshot.Budget.HasUnknownUsage);
    }

    [Fact]
    public async Task ALapsedClaim_KeepsItsReservation_SoALateChargeIsNotANoOp()
    {
        // The same window reached by a cancel or a transport failure rather than a settle: the
        // reservation is the only evidence of cost, so a charge that arrives after the lease lapsed
        // must still land. Charging is the conservative direction; dropping it is the bug.
        var grant = Grant(requestLimit: 5, maxConcurrent: 1);
        await fixture.CreateStore().RegisterAsync(grant, Budget(), CancellationToken.None);
        var lease = new GrantLeaseOptions();

        var store = fixture.CreateStore();
        var claim = await store.TryBeginRequestAsync(grant.TokenHash, Now, 4_000, 1_000, CancellationToken.None);
        Assert.True(claim.IsAllowed);

        await store.TryBeginRequestAsync(
            grant.TokenHash, Now + lease.LeaseDuration, 0, 0, CancellationToken.None);

        await store.ChargeReservedAsync(grant.TokenHash, claim.ClaimId!, CancellationToken.None);

        var snapshot = await store.FindAsync(grant.TokenHash, CancellationToken.None);
        Assert.NotNull(snapshot);
        Assert.Equal(4_000, snapshot.Budget.ActualInputTokens);
        Assert.Equal(1_000, snapshot.Budget.ActualOutputTokens);
        Assert.Equal(1, snapshot.Budget.ActualRequests);
        Assert.Equal(0, snapshot.Budget.OutstandingInputReservations);
    }

    [Fact]
    public async Task ASettledRequest_IsNotReturnedToTheBudgetByExpiry()
    {
        // The conservative direction for the fix: releasing on expiry must not hand back budget for
        // a request that really ran. Settlement removes the claim row, so the later prune finds
        // nothing to release and the actual usage stays charged.
        var grant = Grant(maxConcurrent: 1);
        await fixture.CreateStore().RegisterAsync(grant, Budget(), CancellationToken.None);
        var lease = new GrantLeaseOptions();

        var claim = await fixture.CreateStore()
            .TryBeginRequestAsync(grant.TokenHash, Now, 4_000, 1_000, CancellationToken.None);
        Assert.True(claim.IsAllowed);

        await fixture.CreateStore().SettleAsync(
            grant.TokenHash, claim.ClaimId!, actualInputTokens: 900, actualOutputTokens: 100, CancellationToken.None);

        // Advance past the lease so the next claim prunes whatever the claim left behind.
        await fixture.CreateStore().TryBeginRequestAsync(
            grant.TokenHash,
            Now + lease.LeaseDuration,
            0,
            0,
            CancellationToken.None);

        var snapshot = await fixture.CreateStore().FindAsync(grant.TokenHash, CancellationToken.None);
        Assert.NotNull(snapshot);
        Assert.Equal(900, snapshot.Budget.ActualInputTokens);
        Assert.Equal(100, snapshot.Budget.ActualOutputTokens);
        Assert.Equal(1, snapshot.Budget.ActualRequests);
        Assert.Equal(0, snapshot.Budget.OutstandingInputReservations);
        Assert.False(snapshot.Budget.HasUnknownUsage);
    }

    [Fact]
    public async Task AChargedCancellation_SpendsTheReservation_RatherThanReturningIt()
    {
        // Issue #12: a cancelled or failed request was already handed to the provider, so its
        // reservation must be spent, not returned. The three outcomes are distinct — settle records
        // observed usage, charge spends the reservation, and expiry returns it — and only expiry and
        // an unused end are allowed to give budget back.
        var grant = Grant(maxConcurrent: 1);
        await fixture.CreateStore().RegisterAsync(grant, Budget(), CancellationToken.None);

        var store = fixture.CreateStore();
        var claim = await store.TryBeginRequestAsync(grant.TokenHash, Now, 4_000, 1_000, CancellationToken.None);
        Assert.True(claim.IsAllowed);

        await store.ChargeReservedAsync(grant.TokenHash, claim.ClaimId!, CancellationToken.None);

        var snapshot = await store.FindAsync(grant.TokenHash, CancellationToken.None);
        Assert.NotNull(snapshot);
        // Charged at the reserved amount as actual usage, and no longer outstanding.
        Assert.Equal(4_000, snapshot.Budget.ActualInputTokens);
        Assert.Equal(1_000, snapshot.Budget.ActualOutputTokens);
        Assert.Equal(1, snapshot.Budget.ActualRequests);
        Assert.Equal(0, snapshot.Budget.OutstandingInputReservations);
        Assert.Equal(0, snapshot.Budget.OutstandingRequestReservations);
        Assert.False(snapshot.Budget.HasUnknownUsage);
        Assert.Empty(snapshot.InFlight.Leases);
    }

    [Fact]
    public async Task AChargedClaim_IsNotReturnedToTheBudgetByExpiry()
    {
        // The conservative direction for the charge: once a claim is charged the row is gone, so a
        // later prune cannot hand its reservation back. Restoring the old release-as-unused path for
        // a cancelled request makes this fail because the charge would be missing.
        var grant = Grant(maxConcurrent: 1);
        await fixture.CreateStore().RegisterAsync(grant, Budget(), CancellationToken.None);
        var lease = new GrantLeaseOptions();

        var store = fixture.CreateStore();
        var claim = await store.TryBeginRequestAsync(grant.TokenHash, Now, 4_000, 1_000, CancellationToken.None);
        Assert.True(claim.IsAllowed);
        await store.ChargeReservedAsync(grant.TokenHash, claim.ClaimId!, CancellationToken.None);

        // A later claim prunes whatever was left. The charged row is already gone.
        await store.TryBeginRequestAsync(grant.TokenHash, Now + lease.LeaseDuration, 0, 0, CancellationToken.None);

        var snapshot = await store.FindAsync(grant.TokenHash, CancellationToken.None);
        Assert.NotNull(snapshot);
        Assert.Equal(4_000, snapshot.Budget.ActualInputTokens);
        Assert.Equal(1_000, snapshot.Budget.ActualOutputTokens);
        Assert.Equal(1, snapshot.Budget.ActualRequests);
        Assert.Equal(0, snapshot.Budget.OutstandingInputReservations);
    }

    [Fact]
    public async Task AChargeAfterTheReservationWasAbandoned_DoesNotDoubleCharge()
    {
        // The genuinely-abandoned case: the claim lapsed and then outlived its hold, so the prune
        // returned the budget. A charge arriving after that finds nothing and is a no-op — returning
        // the budget and charging it are exclusive, and doing both would count the same reservation
        // twice. The window before the hold passes is covered by
        // ALapsedClaim_KeepsItsReservation_SoALateChargeIsNotANoOp.
        var grant = Grant(maxConcurrent: 1, requestLimit: 5);
        await fixture.CreateStore().RegisterAsync(grant, Budget(), CancellationToken.None);
        var lease = new GrantLeaseOptions();

        var store = fixture.CreateStore();
        var claim = await store.TryBeginRequestAsync(grant.TokenHash, Now, 4_000, 1_000, CancellationToken.None);
        Assert.True(claim.IsAllowed);

        // Someone else claims after the lease and its hold have passed, releasing the row.
        await store.TryBeginRequestAsync(
            grant.TokenHash, Now + lease.LeaseDuration + lease.LapsedHoldDuration, 0, 0, CancellationToken.None);

        await store.ChargeReservedAsync(grant.TokenHash, claim.ClaimId!, CancellationToken.None);

        var snapshot = await store.FindAsync(grant.TokenHash, CancellationToken.None);
        Assert.NotNull(snapshot);
        Assert.Equal(0, snapshot.Budget.ActualInputTokens);
        Assert.Equal(0, snapshot.Budget.ActualRequests);
    }

    [Fact]
    public async Task EndingARequestReleasesItsReservation_WithoutRecordingUsage()
    {
        // Dispose ends the claim before any provider call for a request that is cancelled early.
        // That must return the reservation, not charge it as a completed request.
        var grant = Grant(maxConcurrent: 1);
        await fixture.CreateStore().RegisterAsync(grant, Budget(), CancellationToken.None);

        var store = fixture.CreateStore();
        var claim = await store.TryBeginRequestAsync(grant.TokenHash, Now, 4_000, 1_000, CancellationToken.None);
        Assert.True(claim.IsAllowed);

        await store.EndRequestAsync(grant.TokenHash, claim.ClaimId!, CancellationToken.None);

        var snapshot = await store.FindAsync(grant.TokenHash, CancellationToken.None);
        Assert.NotNull(snapshot);
        Assert.Equal(0, snapshot.Budget.OutstandingInputReservations);
        Assert.Equal(0, snapshot.Budget.OutstandingRequestReservations);
        Assert.Equal(0, snapshot.Budget.ActualRequests);
        Assert.Empty(snapshot.InFlight.Leases);
    }

    [Fact]
    public async Task ALongRequestThatKeepsRenewingItsLease_IsNotKilled()
    {
        // The other direction. A genuinely long request renews its lease before it expires, so it
        // survives well past a single lease window and still holds its slot the whole time.
        var grant = Grant(maxConcurrent: 1);
        await fixture.CreateStore().RegisterAsync(grant, Budget(), CancellationToken.None);
        var lease = new GrantLeaseOptions();

        var claim = await fixture.CreateStore()
            .TryBeginRequestAsync(grant.TokenHash, Now, 0, 0, CancellationToken.None);
        Assert.True(claim.IsAllowed);

        // Renew a few times, each just before the previous lease would have lapsed, as the
        // heartbeat does. The total elapsed time is far longer than one lease.
        var store = fixture.CreateStore();
        var at = Now;
        for (var i = 0; i < 5; i++)
        {
            at += lease.LeaseDuration - TimeSpan.FromSeconds(1);
            Assert.True(await store.RenewRequestAsync(grant.TokenHash, claim.ClaimId!, at, CancellationToken.None));
        }

        // Even though more than a whole lease window has elapsed since the claim, the slot is still
        // held: the renewals kept it alive, so a second request is still refused.
        var blocked = await store.TryBeginRequestAsync(grant.TokenHash, at, 0, 0, CancellationToken.None);
        Assert.Equal(ModelAccessDenial.ConcurrencyLimitReached, blocked.Denial);

        // And releasing it frees the slot immediately.
        await store.EndRequestAsync(grant.TokenHash, claim.ClaimId!, CancellationToken.None);
        Assert.True((await store.TryBeginRequestAsync(grant.TokenHash, at, 0, 0, CancellationToken.None)).IsAllowed);
    }

    [Fact]
    public async Task ARenewalAfterTheLeaseExpired_IsRefusedRatherThanRevivingTheSlot()
    {
        // A beat that arrives too late must not resurrect a claim whose slot another request may
        // already hold; that would put two requests in flight against a cap of one.
        var grant = Grant(maxConcurrent: 1);
        await fixture.CreateStore().RegisterAsync(grant, Budget(), CancellationToken.None);
        var lease = new GrantLeaseOptions();

        var store = fixture.CreateStore();
        var claim = await store.TryBeginRequestAsync(grant.TokenHash, Now, 0, 0, CancellationToken.None);
        Assert.True(claim.IsAllowed);

        var late = Now + lease.LeaseDuration + TimeSpan.FromSeconds(1);
        Assert.False(await store.RenewRequestAsync(grant.TokenHash, claim.ClaimId!, late, CancellationToken.None));

        var second = await store.TryBeginRequestAsync(grant.TokenHash, late, 0, 0, CancellationToken.None);
        Assert.True(second.IsAllowed);
    }

    [Fact]
    public async Task AnOrdinaryCredential_CannotSpendTheFinalizationReserve()
    {
        // The reserve exists so finalization has budget after ordinary work is done. An ordinary
        // token must not reach it, because that token lives in the untrusted workspace; otherwise
        // the reserve is just extra budget with extra steps. SPEC §15.2, ADR-0018.
        var grant = Grant(maxConcurrent: 1);
        // 2,000 usable input after the 1,000 finalization reserve; ask for 2,500.
        await fixture.CreateStore().RegisterAsync(grant, Budget(inputLimit: 3_000), CancellationToken.None);

        var refused = await fixture.CreateStore()
            .TryBeginRequestAsync(grant.TokenHash, Now, 2_500, 0, CancellationToken.None);

        Assert.Equal(ModelAccessDenial.BudgetExhausted, refused.Denial);
    }

    [Fact]
    public async Task AFinalizationCredential_CanSpendTheFinalizationReserve()
    {
        // The other half of the requirement: the reserve must be reachable, or setting it aside
        // merely starves finalization. The same request the ordinary token was refused reaches it.
        // SPEC §15.2, ADR-0018.
        var budget = Budget(inputLimit: 3_000);
        await fixture.CreateStore().RegisterAsync(Grant(maxConcurrent: 1), budget, CancellationToken.None);
        await fixture.CreateStore()
            .RegisterAsync(FinalizationCredential(), budget, CancellationToken.None);

        var allowed = await fixture.CreateStore()
            .TryBeginRequestAsync("final-attempt-1", Now, 2_500, 0, CancellationToken.None);

        Assert.True(allowed.IsAllowed);
    }

    [Fact]
    public async Task BothCredentials_ShareOneLedger_SoNeitherCanExceedTheHardLimit()
    {
        // Two credentials must not mean two counters. If the finalization token had its own ledger it
        // would believe it had the full limit available and could double the attempt's spend. Here
        // the ordinary credential spends most of the usable budget, and the finalization credential
        // is refused the amount that would exceed the one limit. SPEC §15.2, ADR-0018.
        var budget = Budget(inputLimit: 3_000);
        await fixture.CreateStore().RegisterAsync(Grant(maxConcurrent: 5), budget, CancellationToken.None);
        await fixture.CreateStore()
            .RegisterAsync(FinalizationCredential(), budget, CancellationToken.None);

        var store = fixture.CreateStore();
        var ordinary = await store.TryBeginRequestAsync("hash-attempt-1", Now, 1_800, 0, CancellationToken.None);
        Assert.True(ordinary.IsAllowed);

        // 2,000 usable + 1,000 reserve = 3,000 total; 1,800 is spent, so 1,200 remains.
        var finalization = await store.TryBeginRequestAsync("final-attempt-1", Now, 1_500, 0, CancellationToken.None);

        Assert.Equal(ModelAccessDenial.BudgetExhausted, finalization.Denial);
    }

    [Fact]
    public async Task RevokingTheOrdinaryScope_LeavesTheFinalizationCredentialUsable()
    {
        // The transition to finalizing replaces ordinary access: the ordinary credential is
        // withdrawn and the finalization credential carries on. Revoking everything instead would
        // make finalization impossible, which is the stuck state this fixes. SPEC §15.2, ADR-0018.
        var budget = Budget();
        await fixture.CreateStore().RegisterAsync(Grant(), budget, CancellationToken.None);
        await fixture.CreateStore()
            .RegisterAsync(FinalizationCredential(), budget, CancellationToken.None);

        var revoked = await fixture.CreateStore()
            .RevokeAsync("attempt-1", GrantScope.Ordinary, Now, CancellationToken.None);
        Assert.Equal(1, revoked.RevokedCount);

        var store = fixture.CreateStore();
        var ordinary = await store.TryBeginRequestAsync("hash-attempt-1", Now, 0, 0, CancellationToken.None);
        var finalization = await store.TryBeginRequestAsync("final-attempt-1", Now, 0, 0, CancellationToken.None);

        Assert.Equal(ModelAccessDenial.TokenRevoked, ordinary.Denial);
        Assert.True(finalization.IsAllowed);
    }

    [Fact]
    public async Task RevokingWithoutAScope_WithdrawsBothCredentials()
    {
        // The hard limit and the operator want everything gone, finalization included: SPEC §15.2
        // grants no budget beyond the overall hard limit, even to finalization.
        var budget = Budget();
        await fixture.CreateStore().RegisterAsync(Grant(maxConcurrent: 5), budget, CancellationToken.None);
        await fixture.CreateStore()
            .RegisterAsync(FinalizationCredential(), budget, CancellationToken.None);

        await fixture.CreateStore().RevokeAsync("attempt-1", scope: null, Now, CancellationToken.None);

        var store = fixture.CreateStore();
        Assert.Equal(
            ModelAccessDenial.TokenRevoked,
            (await store.TryBeginRequestAsync("hash-attempt-1", Now, 0, 0, CancellationToken.None)).Denial);
        Assert.Equal(
            ModelAccessDenial.TokenRevoked,
            (await store.TryBeginRequestAsync("final-attempt-1", Now, 0, 0, CancellationToken.None)).Denial);
    }

    [Fact]
    public async Task AFinalizingRun_CanSpendRequestsAfterOrdinaryWorkExhaustedTheCap()
    {
        // Issue #17: the request cap used to be grant-wide and checked before the credential's scope,
        // so an attempt that spent its ordinary allowance could not finalize even though the reserve
        // existed for exactly that. The ordinary credential now counts against its own allowance and
        // the finalization credential against its own, over one ledger. SPEC §15.2, ADR-0019.
        await fixture.CreateStore().RegisterAsync(Grant(requestLimit: 3, maxConcurrent: 5), Budget(), CancellationToken.None);
        var store = fixture.CreateStore();

        for (var i = 0; i < 3; i++)
        {
            var ordinary = await store.TryBeginRequestAsync("hash-attempt-1", Now, 0, 0, CancellationToken.None);
            Assert.True(ordinary.IsAllowed);
            await store.EndRequestAsync("hash-attempt-1", ordinary.ClaimId!, CancellationToken.None);
        }

        // The agent's own token is refused exactly as before.
        Assert.Equal(
            ModelAccessDenial.RequestLimitReached,
            (await store.TryBeginRequestAsync("hash-attempt-1", Now, 0, 0, CancellationToken.None)).Denial);

        // The operator mints the finalization credential on the transition, with a 2-request
        // allowance. It must be usable although the ordinary cap is spent, which is the bug.
        await store.RegisterAsync(FinalizationCredential(requestLimit: 2), Budget(), CancellationToken.None);

        var finalization = await store.TryBeginRequestAsync("final-attempt-1", Now, 0, 0, CancellationToken.None);
        Assert.True(finalization.IsAllowed);

        // The agent still cannot extend its own allowance: ordinary remains at its cap.
        Assert.Equal(
            ModelAccessDenial.RequestLimitReached,
            (await store.TryBeginRequestAsync("hash-attempt-1", Now, 0, 0, CancellationToken.None)).Denial);
    }

    [Fact]
    public async Task OneRequestCeiling_BoundsOrdinaryAndFinalizationTogether()
    {
        // Per-credential counting must not become two ceilings. The grant row's limit is the sum of
        // the credentials' allowances, so once both have spent theirs the attempt is finished — the
        // same structural "one ledger" rule the budget counters follow. SPEC §15.2, ADR-0019.
        await fixture.CreateStore().RegisterAsync(Grant(requestLimit: 1, maxConcurrent: 5), Budget(), CancellationToken.None);
        var store = fixture.CreateStore();
        await store.RegisterAsync(FinalizationCredential(requestLimit: 1), Budget(), CancellationToken.None);

        var ordinary = await store.TryBeginRequestAsync("hash-attempt-1", Now, 0, 0, CancellationToken.None);
        var finalization = await store.TryBeginRequestAsync("final-attempt-1", Now, 0, 0, CancellationToken.None);
        Assert.True(ordinary.IsAllowed);
        Assert.True(finalization.IsAllowed);

        // The attempt-wide total is 1 + 1 = 2, the sum of the two credentials' allowances. The
        // credential's own allowance is what its snapshot carries, so the ceiling is proven by what
        // both credentials are refused below, not by reading one credential's limit back.
        var snapshot = await store.FindAsync("hash-attempt-1", CancellationToken.None);
        Assert.NotNull(snapshot);
        Assert.Equal(2, snapshot.RequestsUsed);

        await store.EndRequestAsync("final-attempt-1", finalization.ClaimId!, CancellationToken.None);
        await store.EndRequestAsync("hash-attempt-1", ordinary.ClaimId!, CancellationToken.None);

        // Both credentials are at their own caps, and the attempt ceiling is spent as well.
        Assert.Equal(
            ModelAccessDenial.RequestLimitReached,
            (await store.TryBeginRequestAsync("hash-attempt-1", Now, 0, 0, CancellationToken.None)).Denial);
        Assert.Equal(
            ModelAccessDenial.RequestLimitReached,
            (await store.TryBeginRequestAsync("final-attempt-1", Now, 0, 0, CancellationToken.None)).Denial);
    }

    [Fact]
    public async Task AttachingAFinalizationCredential_WidensTheCeilingByExactlyItsAllowance()
    {
        // The ceiling is the sum of the allowances, so attaching can never refuse a credential that
        // still has allowance of its own — and it can never grant more than that allowance either.
        // Ordinary is already at its cap of 2; the finalization credential's 2 are exactly what the
        // attempt gains. SPEC §15.2, ADR-0019.
        await fixture.CreateStore().RegisterAsync(Grant(requestLimit: 2, maxConcurrent: 5), Budget(), CancellationToken.None);
        var store = fixture.CreateStore();

        for (var i = 0; i < 2; i++)
        {
            var claim = await store.TryBeginRequestAsync("hash-attempt-1", Now, 0, 0, CancellationToken.None);
            Assert.True(claim.IsAllowed);
            await store.EndRequestAsync("hash-attempt-1", claim.ClaimId!, CancellationToken.None);
        }

        await store.RegisterAsync(FinalizationCredential(requestLimit: 2), Budget(), CancellationToken.None);

        for (var i = 0; i < 2; i++)
        {
            Assert.True(
                (await store.TryBeginRequestAsync("final-attempt-1", Now, 0, 0, CancellationToken.None)).IsAllowed);
        }

        // Four requests, the sum of the two allowances, is the attempt's whole ceiling.
        Assert.Equal(
            ModelAccessDenial.RequestLimitReached,
            (await store.TryBeginRequestAsync("final-attempt-1", Now, 0, 0, CancellationToken.None)).Denial);

        var snapshot = await store.FindAsync("final-attempt-1", CancellationToken.None);
        Assert.NotNull(snapshot);
        Assert.Equal(4, snapshot.RequestsUsed);

        // The credential's slice is its own 2; the attempt's ceiling, which the budget arithmetic
        // reports, is the 2 + 2 the attempt agreed to. SPEC §15.2, ADR-0019.
        Assert.Equal(2, snapshot.Grant.RequestLimit);
        Assert.Equal(4, snapshot.Budget.RequestLimit);
    }

    [Fact]
    public async Task RegisteringAFinalizationCredential_DoesNotResetRequestSpend()
    {
        // Attaching must not hand the attempt a fresh request budget any more than a fresh token
        // budget: the ordinary credential's count survives the registration. SPEC §15.2, ADR-0019.
        await fixture.CreateStore().RegisterAsync(Grant(requestLimit: 5, maxConcurrent: 5), Budget(), CancellationToken.None);
        var store = fixture.CreateStore();

        var claim = await store.TryBeginRequestAsync("hash-attempt-1", Now, 0, 0, CancellationToken.None);
        Assert.True(claim.IsAllowed);
        await store.EndRequestAsync("hash-attempt-1", claim.ClaimId!, CancellationToken.None);

        await store.RegisterAsync(FinalizationCredential(requestLimit: 2), Budget(), CancellationToken.None);

        var snapshot = await store.FindAsync("hash-attempt-1", CancellationToken.None);
        Assert.NotNull(snapshot);
        Assert.Equal(1, snapshot.CredentialRequestsUsed);
        Assert.Equal(1, snapshot.RequestsUsed);
    }

    [Fact]
    public async Task RegisteringAFinalizationCredential_DoesNotResetSpend()
    {
        // A transition to finalizing must not hand the attempt a fresh budget: SPEC §15.2 says the
        // finalization scope grants no budget beyond the overall hard limit. Re-registering the
        // grant row is an upsert that leaves the counters alone. SPEC §15.2, ADR-0018.
        var budget = Budget();
        await fixture.CreateStore().RegisterAsync(Grant(), budget, CancellationToken.None);

        var store = fixture.CreateStore();
        var ordinary = await store.TryBeginRequestAsync("hash-attempt-1", Now, 4_000, 1_000, CancellationToken.None);
        Assert.True(ordinary.IsAllowed);
        await store.SettleAsync("hash-attempt-1", ordinary.ClaimId!, 500, 100, CancellationToken.None);

        await store.RegisterAsync(FinalizationCredential(), budget, CancellationToken.None);

        var snapshot = await store.FindAsync("final-attempt-1", CancellationToken.None);
        Assert.NotNull(snapshot);
        Assert.Equal(500, snapshot.Budget.ActualInputTokens);
        Assert.Equal(1, snapshot.Budget.ActualRequests);
    }

    [Fact]
    public async Task AnUnknownToken_IsRefusedRatherThanCreated()
    {
        var decision = await fixture.CreateStore()
            .TryBeginRequestAsync("no-such-hash", Now, 0, 0, CancellationToken.None);

        Assert.Equal(ModelAccessDenial.TokenUnknown, decision.Denial);
    }

    [Fact]
    public async Task AnExpiredGrant_IsRefusedFromTheDatabase()
    {
        var grant = Grant(attemptId: "attempt-expired");
        await fixture.CreateStore().RegisterAsync(grant, Budget(), CancellationToken.None);

        var decision = await fixture.CreateStore()
            .TryBeginRequestAsync(grant.TokenHash, Now.AddHours(2), 0, 0, CancellationToken.None);

        Assert.Equal(ModelAccessDenial.TokenExpired, decision.Denial);
    }
}
