using ForgeFleet.Contracts.Llm;

namespace ForgeFleet.Contracts.Tests;

public sealed class ModelAccessGrantTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    private static ModelAccessGrant CreateGrant(
        DateTimeOffset? expiresAt = null,
        DateTimeOffset? revokedAt = null,
        int requestLimit = 10,
        int maxConcurrentRequests = 1) => new()
        {
            AttemptId = "attempt-1",
            TokenHash = "hash",
            AllowedModels = new HashSet<string>(["model-a"], StringComparer.Ordinal),
            ExpiresAt = expiresAt ?? Now.AddMinutes(30),
            RequestLimit = requestLimit,
            MaxConcurrentRequests = maxConcurrentRequests,
            RevokedAt = revokedAt,
        };

    [Fact]
    public void AValidGrant_AllowsAnAllowedModel()
    {
        var decision = CreateGrant().Evaluate("model-a", Now, requestsUsed: 0, inFlight: 0);

        Assert.True(decision.IsAllowed);
        Assert.Equal(ModelAccessDenial.None, decision.Denial);
    }

    [Fact]
    public void AnUnlistedModel_IsRefusedRatherThanSubstituted()
    {
        // SPEC §16.3: no silent substitution of a different model.
        var decision = CreateGrant().Evaluate("model-b", Now, requestsUsed: 0, inFlight: 0);

        Assert.False(decision.IsAllowed);
        Assert.Equal(ModelAccessDenial.ModelNotAllowed, decision.Denial);
    }

    [Fact]
    public void ModelMatching_IsCaseSensitive()
    {
        var decision = CreateGrant().Evaluate("MODEL-A", Now, requestsUsed: 0, inFlight: 0);

        Assert.Equal(ModelAccessDenial.ModelNotAllowed, decision.Denial);
    }

    [Fact]
    public void AnExpiredGrant_IsRefusedAtTheBoundary()
    {
        var grant = CreateGrant(expiresAt: Now);

        Assert.Equal(ModelAccessDenial.TokenExpired, grant.Evaluate("model-a", Now, 0, 0).Denial);
    }

    [Fact]
    public void ARevokedGrant_IsRefusedEvenBeforeItsTtl()
    {
        // SPEC LLM-04: revocation must work regardless of expiry or agent state.
        var grant = CreateGrant(revokedAt: Now.AddMinutes(-1));

        Assert.Equal(ModelAccessDenial.TokenRevoked, grant.Evaluate("model-a", Now, 0, 0).Denial);
    }

    [Fact]
    public void RevocationOutranksAnUnknownModel_SoARevokedTokenLeaksNothing()
    {
        var grant = CreateGrant(revokedAt: Now.AddMinutes(-1));

        Assert.Equal(ModelAccessDenial.TokenRevoked, grant.Evaluate("some-other-model", Now, 0, 0).Denial);
    }

    [Fact]
    public void TheRequestCap_IsInclusiveOfTheLastAllowedRequest()
    {
        var grant = CreateGrant(requestLimit: 2);

        Assert.True(grant.Evaluate("model-a", Now, requestsUsed: 1, inFlight: 0).IsAllowed);
        Assert.Equal(
            ModelAccessDenial.RequestLimitReached,
            grant.Evaluate("model-a", Now, requestsUsed: 2, inFlight: 0).Denial);
    }

    [Fact]
    public void ACredentialCarriesItsOwnRequestAllowance_NotTheAttemptCeiling()
    {
        // One attempt has two credentials over one ledger, and each has its own request allowance.
        // A finalizing run must not be refused merely because ordinary work spent the ordinary cap,
        // so admission is decided against the presenting credential's allowance and counter.
        // SPEC §15.2, ADR-0019.
        var finalization = CreateGrant(requestLimit: 10).WithCredential(
            "final-hash",
            GrantScope.Finalization,
            requestLimit: 2,
            revokedAt: null);

        Assert.Equal(2, finalization.RequestLimit);
        Assert.True(finalization.Evaluate("model-a", Now, requestsUsed: 1, inFlight: 0).IsAllowed);
        Assert.Equal(
            ModelAccessDenial.RequestLimitReached,
            finalization.Evaluate("model-a", Now, requestsUsed: 2, inFlight: 0).Denial);
    }

    [Fact]
    public void ACredentialScopedCopy_KeepsTheScopeThatDecidesTheReserve()
    {
        // The scope is what makes the finalization reserve reachable, so the copy an admission
        // decision is made against must carry the credential's scope rather than the grant row's.
        // SPEC §15.2, ADR-0018.
        var finalization = CreateGrant().WithCredential(
            "final-hash",
            GrantScope.Finalization,
            requestLimit: 5,
            revokedAt: null);
        var ordinary = CreateGrant().WithCredential(
            "hash",
            GrantScope.Ordinary,
            requestLimit: 5,
            revokedAt: null);

        Assert.True(finalization.MayUseFinalizationReserve);
        Assert.False(ordinary.MayUseFinalizationReserve);
        Assert.Equal("final-hash", finalization.TokenHash);
        Assert.Null(ordinary.RevokedAt);
    }

    [Fact]
    public void TheConcurrencyCap_RefusesASecondInFlightRequest()
    {
        var grant = CreateGrant(maxConcurrentRequests: 1);

        Assert.True(grant.Evaluate("model-a", Now, requestsUsed: 0, inFlight: 0).IsAllowed);
        Assert.Equal(
            ModelAccessDenial.ConcurrencyLimitReached,
            grant.Evaluate("model-a", Now, requestsUsed: 0, inFlight: 1).Denial);
    }

    [Fact]
    public void ADenialWithoutAReason_IsAProgrammingError()
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => ModelAccessDecision.Deny(ModelAccessDenial.None));
    }
}
