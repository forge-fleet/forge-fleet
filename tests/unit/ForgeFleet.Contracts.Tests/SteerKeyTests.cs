using ForgeFleet.Contracts.Runtime;

namespace ForgeFleet.Contracts.Tests;

/// <summary>
/// The extension channel's key is a credential, not a value to format or log. These tests pin the shape the adapter
/// checks before launch; the extension performs the constant-time comparison because it is the process that can act
/// on the instruction. SPEC §16.3, ADR-0043.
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

}
