using ForgeFleet.Contracts.Llm;

namespace ForgeFleet.Contracts.Tests;

public sealed class AttemptTokenTests
{
    [Fact]
    public void CreatedTokens_Differ()
    {
        Assert.NotEqual(AttemptToken.Create(), AttemptToken.Create());
    }

    [Fact]
    public void CreatedTokens_AreUrlSafe()
    {
        var token = AttemptToken.Create();

        Assert.DoesNotContain('+', token);
        Assert.DoesNotContain('/', token);
        Assert.DoesNotContain('=', token);
    }

    [Fact]
    public void Hash_IsStableAndCaseInsensitiveHex()
    {
        var first = AttemptToken.Hash("token-value");
        var second = AttemptToken.Hash("token-value");

        Assert.Equal(first, second);
        Assert.Equal(first.ToLowerInvariant(), first);
        Assert.Equal(64, first.Length);
    }

    [Fact]
    public void Hash_DoesNotContainTheToken()
    {
        var token = AttemptToken.Create();

        Assert.DoesNotContain(token, AttemptToken.Hash(token), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Bearer abc", true)]
    [InlineData("bearer abc", true)]
    [InlineData("Bearer  abc", true)]
    [InlineData("Basic abc", false)]
    [InlineData("Bearer", false)]
    [InlineData("Bearer ", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void TryReadBearer_AcceptsOnlyABearerCredential(string? headerValue, bool expected)
    {
        Assert.Equal(expected, AttemptToken.TryReadBearer(headerValue, out _));
    }

    [Fact]
    public void TryReadBearer_ReturnsTheTokenWithoutTheScheme()
    {
        Assert.True(AttemptToken.TryReadBearer("Bearer secret-value", out var token));
        Assert.Equal("secret-value", token);
    }
}
