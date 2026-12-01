using ForgeFleet.Contracts.Egress;

namespace ForgeFleet.Contracts.Tests;

public sealed class EgressDomainTests
{
    [Theory]
    [InlineData("GitHub.com", "github.com")]
    [InlineData("github.com.", "github.com")]
    [InlineData("  API.NuGet.ORG  ", "api.nuget.org")]
    public void Normalization_IsCaseAndTrailingDotInsensitive(string input, string expected)
    {
        Assert.True(EgressDomain.TryNormalize(input, out var normalized));
        Assert.Equal(expected, normalized);
    }

    [Theory]
    [InlineData("https://github.com")]
    [InlineData("github.com/api")]
    [InlineData("user@github.com")]
    [InlineData("github.com?x=1")]
    [InlineData("-bad.example.com")]
    [InlineData("")]
    public void AUrlOrMalformedName_IsRefusedRatherThanGuessed(string input)
    {
        Assert.False(EgressDomain.TryNormalize(input, out _));
    }

    [Theory]
    [InlineData("1.1.1.1", true)]
    [InlineData("8.8.8.8", true)]
    [InlineData("[2001:4860:4860::8888]", true)]
    [InlineData("::1", true)]
    [InlineData("github.com", false)]
    [InlineData("10.0.0.1.example.com", false)]
    public void IpLiterals_AreRecognized(string input, bool expected)
    {
        Assert.Equal(expected, EgressDomain.TryParseIpLiteral(input, out _));
    }

    [Fact]
    public void AWildcard_MatchesSubdomainsButNotTheApexOrAnUnrelatedHost()
    {
        // docs/egress-profiles.md §3.1: wildcards use label-boundary semantics.
        Assert.True(EgressDomain.Matches("example.com", "a.example.com", wildcard: true));
        Assert.True(EgressDomain.Matches("example.com", "a.b.example.com", wildcard: true));
        Assert.False(EgressDomain.Matches("example.com", "example.com", wildcard: true));
        Assert.False(EgressDomain.Matches("example.com", "notexample.com", wildcard: true));
    }

    [Theory]
    [InlineData("*.example.com", "example.com", true)]
    [InlineData("github.com", "github.com", false)]
    [InlineData("*", "", false)]
    [InlineData("api.*.com", "", false)]
    public void EntryParsing_SeparatesTheNameFromTheWildcard(string entry, string expectedName, bool expectedWildcard)
    {
        var ok = EgressDomain.TryParseEntry(entry, out var name, out var wildcard);

        if (expectedWildcard || expectedName.Length > 0)
        {
            Assert.True(ok);
            Assert.Equal(expectedName, name);
            Assert.Equal(expectedWildcard, wildcard);
        }
        else
        {
            Assert.False(ok);
        }
    }
}
