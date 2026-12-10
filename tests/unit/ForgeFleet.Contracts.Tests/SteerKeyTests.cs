using ForgeFleet.Contracts.Runtime;

namespace ForgeFleet.Contracts.Tests;

/// <summary>
/// The extension channel's key is a credential, not a value to format or log. These tests pin the shape the adapter
/// checks before launch and the constant-time comparison that refuses a wrong key before a delivery request is sent.
/// SPEC §16.3, ADR-0043.
/// </summary>
public sealed class SteerKeyTests
{
    [Fact]
    public void Create_ProducesADistinctWellFormedKey()
    {
        var first = SteerKey.Create();
        var second = SteerKey.Create();

        Assert.True(SteerKey.IsWellFormed(first));
        Assert.True(SteerKey.IsWellFormed(second));
        Assert.NotEqual(first, second);
        Assert.Equal(43, first.Length);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("too-short")]
    [InlineData("not+base64url/aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    public void IsWellFormed_RefusesAnythingTheRepositoryDidNotMint(string? value) =>
        Assert.False(SteerKey.IsWellFormed(value));

    [Fact]
    public void Matches_IsTrueOnlyForTheSameKey()
    {
        var key = SteerKey.Create();
        var other = SteerKey.Create();

        Assert.True(SteerKey.Matches(key, key));
        Assert.False(SteerKey.Matches(key, other));
        Assert.False(SteerKey.Matches(key, null));
        Assert.False(SteerKey.Matches(null, key));
    }
}
