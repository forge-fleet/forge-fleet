using ForgeFleet.Contracts.Egress;

namespace ForgeFleet.Contracts.Tests;

public sealed class EgressPolicyTests
{
    private static EgressPolicy Policy(params string[] exact) => new()
    {
        ExactDomains = exact,
        WildcardDomains = [],
        DeniedDomains = [],
        Ports = [443],
    };

    [Fact]
    public void AnAllowedExactHost_IsAllowedOn443()
    {
        Assert.True(Policy("github.com").Allows("github.com", 443));
    }

    [Fact]
    public void ADifferentPort_IsDeniedEvenForAnAllowedHost()
    {
        var decision = Policy("github.com").Evaluate("github.com", 22);

        Assert.False(decision.IsAllowed);
        Assert.Equal(EgressDenialReason.PortNotAllowed, decision.Reason);
    }

    [Fact]
    public void AnIpLiteral_IsDeniedEvenWhenTheAddressWouldResolveToAnAllowedHost()
    {
        // The point of a name allowlist: connecting to the address skips the name check.
        var decision = Policy("1.1.1.1").Evaluate("1.1.1.1", 443);

        Assert.False(decision.IsAllowed);
        Assert.Equal(EgressDenialReason.IpLiteral, decision.Reason);
    }

    [Fact]
    public void AWildcard_PermitsASubdomainButNotTheApex()
    {
        var policy = new EgressPolicy
        {
            ExactDomains = [],
            WildcardDomains = ["example.com"],
            DeniedDomains = [],
            Ports = [443],
        };

        Assert.True(policy.Allows("api.example.com", 443));
        Assert.False(policy.Allows("example.com", 443));
    }

    [Fact]
    public void AnUnlistedHost_IsDeniedWithTheReasonRecorded()
    {
        var decision = Policy("github.com").Evaluate("evil.example", 443);

        Assert.False(decision.IsAllowed);
        Assert.Equal(EgressDenialReason.DomainNotAllowed, decision.Reason);
    }
}
