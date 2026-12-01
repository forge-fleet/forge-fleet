using ForgeFleet.Contracts.Egress;

namespace ForgeFleet.Contracts.Tests;

public sealed class EgressProfileSetTests
{
    private static EgressProfile Profile(
        string name,
        string[]? allowed = null,
        string[]? denied = null,
        string[]? inherits = null,
        int[]? ports = null) => new()
        {
            Name = name,
            AllowedDomains = allowed ?? [],
            DeniedDomains = denied ?? [],
            Inherits = inherits ?? [],
            AllowedPorts = ports ?? [443],
        };

    private static EgressProfileSet Build(params EgressProfile[] profiles)
    {
        var result = EgressProfileSet.Create(profiles);
        return Assert.IsType<EgressPolicySetResult.Success>(result).Profiles;
    }

    private static EgressPolicy Resolve(EgressProfileSet set, params string[] names)
    {
        var result = set.Resolve(names, EgressLimits.Reference);
        return Assert.IsType<EgressPolicySetResult<EgressPolicy>.Success>(result).Value;
    }

    [Fact]
    public void Inheritance_IsFlattenedIntoTheEffectivePolicy()
    {
        var set = Build(
            Profile("github", ["github.com", "api.github.com"]),
            Profile("docs-dotnet", ["learn.microsoft.com"], inherits: ["github"]));

        var policy = Resolve(set, "docs-dotnet");

        Assert.Equal(["api.github.com", "github.com", "learn.microsoft.com"], policy.ExactDomains);
    }

    [Fact]
    public void ADiamond_ExpandsEachProfileOnce()
    {
        var set = Build(
            Profile("base", ["example.com"]),
            Profile("left", inherits: ["base"]),
            Profile("right", inherits: ["base"]),
            Profile("top", inherits: ["left", "right"]));

        var policy = Resolve(set, "top");

        Assert.Equal(["example.com"], policy.ExactDomains);
    }

    [Fact]
    public void ACycle_IsRejectedAtConstruction()
    {
        var result = EgressProfileSet.Create([
            Profile("a", inherits: ["b"]),
            Profile("b", inherits: ["a"]),
        ]);

        var failure = Assert.IsType<EgressPolicySetResult.Failure>(result);
        Assert.Contains(failure.Errors, e => e.Contains("cycle", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void AnUnknownInheritedProfile_IsRejectedAtConstruction()
    {
        var result = EgressProfileSet.Create([Profile("a", inherits: ["missing"])]);

        var failure = Assert.IsType<EgressPolicySetResult.Failure>(result);
        Assert.Contains(failure.Errors, e => e.Contains("missing", StringComparison.Ordinal));
    }

    [Fact]
    public void AssigningAnUnknownProfile_FailsRatherThanGrantingLessOrMoreAccess()
    {
        var set = Build(Profile("github", ["github.com"]));

        var result = set.Resolve(["github", "typo"], EgressLimits.Reference);

        var failure = Assert.IsType<EgressPolicySetResult<EgressPolicy>.Failure>(result);
        Assert.Contains(failure.Errors, e => e.Contains("typo", StringComparison.Ordinal));
    }

    [Fact]
    public void AProfileCannotAllowADestinationTheInstallationDenies()
    {
        // The deny list is operator configuration, not a compiled-in constant, so the test
        // supplies the installation's list. A deployment reads the same shape from its config.
        var limits = EgressLimits.Reference with { GloballyDeniedDomains = ["api.openai.com"] };
        var set = Build(Profile("leaky", ["api.openai.com"]));

        var result = set.Resolve(["leaky"], limits);

        var failure = Assert.IsType<EgressPolicySetResult<EgressPolicy>.Failure>(result);
        Assert.Contains(failure.Errors, e => e.Contains("globally denied", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void WithNoGlobalDenies_AnOperatorChosenDestinationIsAllowed()
    {
        // The same catalog entry is fine when the installation does not deny it, which is what
        // makes the previous test about configuration rather than about the host name.
        var set = Build(Profile("internal", ["api.openai.com"]));

        var result = set.Resolve(["internal"], EgressLimits.Reference);

        Assert.IsType<EgressPolicySetResult<EgressPolicy>.Success>(result);
    }

    [Fact]
    public void AProfileCannotWidenTheInstallationPortSet()
    {
        var set = Build(Profile("ssh", ["github.com"], ports: [22]));

        var result = set.Resolve(["ssh"], EgressLimits.Reference);

        var failure = Assert.IsType<EgressPolicySetResult<EgressPolicy>.Failure>(result);
        Assert.Contains(failure.Errors, e => e.Contains("port 22", StringComparison.Ordinal));
    }

    [Fact]
    public void AWildcardEntry_BecomesAWildcardNotAnExactDomain()
    {
        var set = Build(Profile("raw", ["*.githubusercontent.com"]));

        var policy = Resolve(set, "raw");

        Assert.Empty(policy.ExactDomains);
        Assert.Equal(["githubusercontent.com"], policy.WildcardDomains);
    }

    [Fact]
    public void DenyBeatsAllow_EvenWhenTheSameProfileListsBoth()
    {
        var set = Build(Profile("conflicted", ["api.example.com"], denied: ["api.example.com"]));

        var policy = Resolve(set, "conflicted");

        Assert.False(policy.Allows("api.example.com", 443));
        Assert.Equal(EgressDenialReason.DeniedDomain, policy.Evaluate("api.example.com", 443).Reason);
    }

    [Fact]
    public void AnEmptyAllowlist_IsOffline()
    {
        var set = Build(Profile("offline"));

        Assert.True(Resolve(set, "offline").IsOffline);
    }
}
