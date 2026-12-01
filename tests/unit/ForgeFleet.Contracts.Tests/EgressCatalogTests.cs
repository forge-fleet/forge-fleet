using ForgeFleet.Contracts.Egress;

namespace ForgeFleet.Contracts.Tests;

/// <summary>
/// Builds the profile set used by the real catalogue. Duplicated here rather than parsed from
/// deploy/policies/egress because the Contracts project must not read the filesystem (ADR-0001);
/// the YAML is validated against the CRD in `make catalog-check` instead. This pins the intent:
/// the composite profiles that ship in Git must resolve, and their known domains must work.
/// </summary>
public sealed class EgressCatalogTests
{
    private static EgressProfileSet Catalog()
    {
        var profiles = new[]
        {
            P("github", ["github.com", "api.github.com"]),
            P("docs-common", ["docs.github.com", "git-scm.com"]),
            P("docs-dotnet", ["learn.microsoft.com", "www.nuget.org"]),
            P("packages-nuget", ["api.nuget.org", "globalcdn.nuget.org"]),
            P("docs-frontend", ["developer.mozilla.org", "react.dev"]),
            P("packages-npm", ["registry.npmjs.org"]),
            P("offline"),
            P("dotnet-developer", inherits: ["github", "docs-common", "docs-dotnet", "packages-nuget"]),
            P("frontend-developer", inherits: ["github", "docs-common", "docs-frontend", "packages-npm"]),
        };

        return Assert.IsType<EgressPolicySetResult.Success>(EgressProfileSet.Create(profiles)).Profiles;
    }

    private static EgressProfile P(string name, string[]? allowed = null, string[]? inherits = null) => new()
    {
        Name = name,
        AllowedDomains = allowed ?? [],
        Inherits = inherits ?? [],
        AllowedPorts = name == "offline" ? [] : [443],
    };

    [Fact]
    public void TheDotnetDeveloperProfile_ReachesGitHubDocsAndNuGet()
    {
        var set = Catalog();
        var policy = Assert.IsType<EgressPolicySetResult<EgressPolicy>.Success>(
            set.Resolve(["dotnet-developer"], EgressLimits.Reference)).Value;

        Assert.True(policy.Allows("github.com", 443));
        Assert.True(policy.Allows("learn.microsoft.com", 443));
        Assert.True(policy.Allows("api.nuget.org", 443));
        Assert.False(policy.Allows("registry.npmjs.org", 443), "npm belongs to the frontend profile");
        Assert.False(policy.Allows("api.openai.com", 443), "global deny still applies");
    }

    [Fact]
    public void TheFrontendDeveloperProfile_DoesNotReachNuGet()
    {
        var set = Catalog();
        var policy = Assert.IsType<EgressPolicySetResult<EgressPolicy>.Success>(
            set.Resolve(["frontend-developer"], EgressLimits.Reference)).Value;

        Assert.True(policy.Allows("registry.npmjs.org", 443));
        Assert.False(policy.Allows("api.nuget.org", 443));
    }

    [Fact]
    public void TheOfflineProfile_CompilesToNoAllowRule()
    {
        var set = Catalog();
        var policy = Assert.IsType<EgressPolicySetResult<EgressPolicy>.Success>(
            set.Resolve(["offline"], EgressLimits.Reference)).Value;

        Assert.True(policy.IsOffline);
        Assert.DoesNotContain("http_access allow", SquidAclCompiler.Compile(policy, "run1").Configuration,
            StringComparison.Ordinal);
    }

    [Fact]
    public void ACompositeProfile_CompilesToADeterministicAcl()
    {
        var set = Catalog();
        var policy = Assert.IsType<EgressPolicySetResult<EgressPolicy>.Success>(
            set.Resolve(["dotnet-developer"], EgressLimits.Reference)).Value;

        var acl = SquidAclCompiler.Compile(policy, "run42");

        Assert.Contains("acl run42_allow dstdomain github.com", acl.Configuration, StringComparison.Ordinal);
        Assert.EndsWith("http_access deny all\n", acl.Configuration, StringComparison.Ordinal);
    }
}
