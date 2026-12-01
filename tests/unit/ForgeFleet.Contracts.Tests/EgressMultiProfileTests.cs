using ForgeFleet.Contracts.Egress;

namespace ForgeFleet.Contracts.Tests;

/// <summary>
/// Multiple profiles are the normal case: an assignment is a set, and the effective policy is
/// their union. These pin the behaviour a caller can rely on. docs/egress-profiles.md §3, §6.
/// </summary>
public sealed class EgressMultiProfileTests
{
    private static EgressProfileSet Catalog() => Assert.IsType<EgressPolicySetResult.Success>(
        EgressProfileSet.Create([
            P("github", ["github.com", "api.github.com"]),
            P("packages-nuget", ["api.nuget.org"]),
            P("packages-npm", ["registry.npmjs.org"]),
            P("offline"),
        ])).Profiles;

    private static EgressProfile P(string name, string[]? allowed = null) => new()
    {
        Name = name,
        AllowedDomains = allowed ?? [],
        Inherits = [],
        AllowedPorts = name == "offline" ? [] : [443],
    };

    private static EgressPolicy Resolve(EgressProfileSet set, params string[] names) =>
        Assert.IsType<EgressPolicySetResult<EgressPolicy>.Success>(
            set.Resolve(names, EgressLimits.Reference)).Value;

    [Fact]
    public void TwoProfiles_UnionTheirDestinations()
    {
        var policy = Resolve(Catalog(), "github", "packages-nuget");

        Assert.Contains("github.com", policy.ExactDomains);
        Assert.Contains("api.nuget.org", policy.ExactDomains);
        Assert.False(policy.Allows("registry.npmjs.org", 443), "npm was not assigned");
    }

    [Fact]
    public void AssigningTheSameProfileTwice_DoesNotDuplicateDestinations()
    {
        var policy = Resolve(Catalog(), "github", "github");

        Assert.Equal(["api.github.com", "github.com"], policy.ExactDomains);
    }

    [Fact]
    public void AnEmptyAssignment_IsOffline_NotUnrestricted()
    {
        var policy = Resolve(Catalog());

        Assert.True(policy.IsOffline);
        Assert.False(policy.Allows("github.com", 443));
    }

    [Fact]
    public void OfflineCombinedWithAnInternetProfile_ResolvesToTheUnion()
    {
        // `offline` contributes no destinations, so it cannot narrow a sibling. The spec says
        // combining it should be rejected unless the administrator replaces it explicitly; that
        // rule belongs to assignment validation in the Control Plane, not to resolution.
        var policy = Resolve(Catalog(), "offline", "github");

        Assert.False(policy.IsOffline);
        Assert.True(policy.Allows("github.com", 443));
    }

    [Fact]
    public void GlobalDenies_ApplyAcrossEveryAssignedProfile()
    {
        var policy = Resolve(Catalog(), "github", "packages-nuget");

        Assert.False(policy.Allows("api.openai.com", 443));
        Assert.Equal(EgressDenialReason.DomainNotAllowed, policy.Evaluate("api.openai.com", 443).Reason);
    }

    [Fact]
    public void ANon443Port_IsDeniedEvenWhenBothProfilesAllowTheHost()
    {
        var policy = Resolve(Catalog(), "github", "packages-nuget");

        Assert.Equal(EgressDenialReason.PortNotAllowed, policy.Evaluate("github.com", 22).Reason);
    }
}
