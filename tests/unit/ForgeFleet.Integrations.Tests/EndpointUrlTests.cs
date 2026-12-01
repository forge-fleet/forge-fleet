using ForgeFleet.Shared;

namespace ForgeFleet.Integrations.Tests;

/// <summary>
/// The trailing slash between a base URL and a fixed path is load-bearing: without it, RFC 3986
/// relative resolution replaces the base's last segment instead of appending to it. These tests
/// pin that, because the failure is a silent call to the wrong endpoint rather than an error.
/// </summary>
public sealed class EndpointUrlTests
{
    [Theory]
    [InlineData("https://ollama.com/v1", "chat/completions", "https://ollama.com/v1/chat/completions")]
    [InlineData("https://ollama.com/v1/", "chat/completions", "https://ollama.com/v1/chat/completions")]
    [InlineData("https://ollama.com", "chat/completions", "https://ollama.com/chat/completions")]
    [InlineData("https://api.github.com", "app/installations/1", "https://api.github.com/app/installations/1")]
    public void APathIsAppended_NotSubstituted(string baseUrl, string path, string expected)
    {
        Assert.Equal(expected, EndpointUrl.Resolve(baseUrl, path).AbsoluteUri);
    }

    [Fact]
    public void TheBasePathSegment_IsNotDropped()
    {
        // The specific regression the separator prevents: /v1 must survive.
        var resolved = EndpointUrl.Resolve("https://ollama.com/v1", "chat/completions");

        Assert.Equal("/v1/chat/completions", resolved.AbsolutePath);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void AnEmptyBase_IsRejected(string baseUrl)
    {
        Assert.Throws<ArgumentException>(() => EndpointUrl.Resolve(baseUrl, "chat/completions"));
    }

    [Fact]
    public void AMalformedBase_IsRejectedRatherThanSilentlyWrong()
    {
        Assert.Throws<UriFormatException>(() => EndpointUrl.Resolve("not a url", "chat/completions"));
    }
}
