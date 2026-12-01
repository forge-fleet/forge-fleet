using ForgeFleet.Contracts.Egress;

namespace ForgeFleet.Contracts.Tests;

public sealed class SquidAclCompilerTests
{
    private static EgressPolicy Policy(
        string[]? exact = null,
        string[]? wildcards = null,
        string[]? denied = null) => new()
        {
            ExactDomains = exact ?? [],
            WildcardDomains = wildcards ?? [],
            DeniedDomains = denied ?? [],
            Ports = [443],
        };

    [Fact]
    public void EveryExactDomain_BecomesItsOwnDstdomainAclLine()
    {
        var acl = SquidAclCompiler.Compile(Policy(exact: ["github.com", "api.github.com"]), "run42");

        Assert.Contains("acl run42_allow dstdomain github.com", acl.Configuration, StringComparison.Ordinal);
        Assert.Contains("acl run42_allow dstdomain api.github.com", acl.Configuration, StringComparison.Ordinal);
    }

    [Fact]
    public void AWildcard_IsRenderedWithTheSquidLeadingDotForm()
    {
        var acl = SquidAclCompiler.Compile(Policy(wildcards: ["githubusercontent.com"]), "run42");

        // Squid's leading dot is what makes it a suffix match in the proxy itself.
        Assert.Contains("acl run42_allow dstdomain .githubusercontent.com", acl.Configuration, StringComparison.Ordinal);
    }

    [Fact]
    public void DenyIsEmittedBeforeAllow_BecauseSquidUsesTheFirstMatch()
    {
        var acl = SquidAclCompiler.Compile(
            Policy(exact: ["api.example.com"], denied: ["api.example.com"]), "run42");

        var lines = acl.Configuration.Split('\n');
        var deny = Array.FindIndex(lines, l => l.StartsWith("http_access deny run42_deny", StringComparison.Ordinal));
        var allow = Array.FindIndex(lines, l => l.StartsWith("http_access allow CONNECT run42_allow", StringComparison.Ordinal));

        Assert.True(deny >= 0, "expected a deny rule");
        Assert.True(allow > deny, "deny must precede allow or it never fires");
    }

    [Fact]
    public void AnOfflinePolicy_HasNoAllowRuleButStillEndsInDeny()
    {
        var acl = SquidAclCompiler.Compile(Policy(), "run42");

        Assert.DoesNotContain("http_access allow", acl.Configuration, StringComparison.Ordinal);
        Assert.EndsWith("http_access deny all\n", acl.Configuration, StringComparison.Ordinal);
    }

    [Fact]
    public void TheSamePolicy_RendersIdentically_SoAReloadCanSkipIt()
    {
        var policy = Policy(exact: ["github.com"], wildcards: ["example.com"]);

        Assert.Equal(
            SquidAclCompiler.Compile(policy, "run42").Configuration,
            SquidAclCompiler.Compile(policy, "run42").Configuration);
    }

    [Theory]
    [InlineData("run 42")]
    [InlineData("42run")]
    [InlineData("run/42")]
    [InlineData("")]
    public void AnUnsafeAclName_IsRejected(string name)
    {
        Assert.Throws<ArgumentException>(() => SquidAclCompiler.Compile(Policy(), name));
    }
}
