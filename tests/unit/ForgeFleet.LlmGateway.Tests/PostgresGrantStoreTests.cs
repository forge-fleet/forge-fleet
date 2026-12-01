using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.Contracts.Llm;
using ForgeFleet.LlmGateway.Persistence;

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
        int maxConcurrent = 1) => new()
        {
            AttemptId = attemptId,
            TokenHash = $"hash-{attemptId}",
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
            instanceA.TryBeginRequestAsync(grant.TokenHash, Now, CancellationToken.None),
            instanceB.TryBeginRequestAsync(grant.TokenHash, Now, CancellationToken.None));

        Assert.Single(results, r => r.IsAllowed);
        Assert.Single(results, r => r.Denial == ModelAccessDenial.ConcurrencyLimitReached);

        var snapshot = await fixture.CreateStore().FindAsync(grant.TokenHash, CancellationToken.None);
        Assert.NotNull(snapshot);
        Assert.Equal(1, snapshot.RequestsUsed);
        Assert.Equal(1, snapshot.InFlight);
    }

    [Fact]
    public async Task TwoInstancesRacingForTheLastRequest_OnlyOneWins()
    {
        var grant = Grant(requestLimit: 1);
        await fixture.CreateStore().RegisterAsync(grant, Budget(), CancellationToken.None);

        var instanceA = fixture.CreateStore();
        var instanceB = fixture.CreateStore();

        var results = await Task.WhenAll(
            instanceA.TryBeginRequestAsync(grant.TokenHash, Now, CancellationToken.None),
            instanceB.TryBeginRequestAsync(grant.TokenHash, Now, CancellationToken.None));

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

        var first = await instanceA.TryReserveAsync(grant.TokenHash, 4_000, 1_000, CancellationToken.None);
        var second = await instanceB.TryReserveAsync(grant.TokenHash, 4_000, 1_000, CancellationToken.None);
        var third = await instanceB.TryReserveAsync(grant.TokenHash, 4_000, 1_000, CancellationToken.None);

        Assert.True(first.IsAllowed);
        Assert.True(second.IsAllowed);

        // 8,000 committed of a usable 9,000: a third 4,000 reservation cannot fit.
        Assert.False(third.IsAllowed);

        var snapshot = await fixture.CreateStore().FindAsync(grant.TokenHash, CancellationToken.None);
        Assert.NotNull(snapshot);
        Assert.Equal(8_000, snapshot.Budget.OutstandingInputReservations);
    }

    [Fact]
    public async Task SettlementOnOneInstance_IsSeenByTheNext()
    {
        var grant = Grant(maxConcurrent: 5);
        await fixture.CreateStore().RegisterAsync(grant, Budget(), CancellationToken.None);

        await fixture.CreateStore().TryReserveAsync(grant.TokenHash, 1_000, 500, CancellationToken.None);
        await fixture.CreateStore().SettleAsync(
            grant.TokenHash, 1_000, 500, actualInputTokens: 400, actualOutputTokens: 250, CancellationToken.None);

        var snapshot = await fixture.CreateStore().FindAsync(grant.TokenHash, CancellationToken.None);

        Assert.NotNull(snapshot);
        Assert.Equal(400, snapshot.Budget.ActualInputTokens);
        Assert.Equal(250, snapshot.Budget.ActualOutputTokens);
        Assert.Equal(0, snapshot.Budget.OutstandingInputReservations);
        Assert.False(snapshot.Budget.HasUnknownUsage);
    }

    [Fact]
    public async Task UnknownUsage_IsRecordedAsUnknownRatherThanFree()
    {
        var grant = Grant(maxConcurrent: 5);
        await fixture.CreateStore().RegisterAsync(grant, Budget(), CancellationToken.None);

        var store = fixture.CreateStore();
        await store.TryReserveAsync(grant.TokenHash, 1_000, 500, CancellationToken.None);
        await store.SettleAsync(grant.TokenHash, 1_000, 500, null, null, CancellationToken.None);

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

        var revoked = await fixture.CreateStore().RevokeAsync("attempt-revoke", Now, CancellationToken.None);
        Assert.True(revoked);

        var next = await fixture.CreateStore().TryBeginRequestAsync(grant.TokenHash, Now, CancellationToken.None);

        Assert.Equal(ModelAccessDenial.TokenRevoked, next.Denial);
    }

    [Fact]
    public async Task RevokingOneAttempt_LeavesAnotherAttemptAlive()
    {
        await fixture.CreateStore().RegisterAsync(Grant(attemptId: "a-revoke"), Budget(), CancellationToken.None);
        await fixture.CreateStore().RegisterAsync(Grant(attemptId: "a-keep"), Budget(), CancellationToken.None);

        await fixture.CreateStore().RevokeAsync("a-revoke", Now, CancellationToken.None);

        var survivor = await fixture.CreateStore()
            .TryBeginRequestAsync("hash-a-keep", Now, CancellationToken.None);

        Assert.True(survivor.IsAllowed);
    }

    [Fact]
    public async Task AnUnknownToken_IsRefusedRatherThanCreated()
    {
        var decision = await fixture.CreateStore()
            .TryBeginRequestAsync("no-such-hash", Now, CancellationToken.None);

        Assert.Equal(ModelAccessDenial.TokenUnknown, decision.Denial);
    }

    [Fact]
    public async Task AnExpiredGrant_IsRefusedFromTheDatabase()
    {
        var grant = Grant(attemptId: "attempt-expired");
        await fixture.CreateStore().RegisterAsync(grant, Budget(), CancellationToken.None);

        var decision = await fixture.CreateStore()
            .TryBeginRequestAsync(grant.TokenHash, Now.AddHours(2), CancellationToken.None);

        Assert.Equal(ModelAccessDenial.TokenExpired, decision.Denial);
    }
}
