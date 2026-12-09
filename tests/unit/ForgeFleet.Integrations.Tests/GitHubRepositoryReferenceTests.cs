namespace ForgeFleet.Integrations.Tests;

/// <summary>
/// The installation token request takes repository names, so the binding has to be reduced to one — or refused.
/// A URL this parser guesses at becomes a token for a repository the run was never bound to. SPEC §18.1.
/// </summary>
public sealed class GitHubRepositoryReferenceTests
{
    [Theory]
    [InlineData("https://github.com/forge-fleet/forge-fleet", "forge-fleet")]
    [InlineData("https://github.com/forge-fleet/forge-fleet.git", "forge-fleet")]
    [InlineData("https://github.com/forge-fleet/forge.fleet", "forge.fleet")]
    [InlineData("https://github.com/forge-fleet/forge-fleet/", "forge-fleet")]
    public void A_canonical_url_yields_the_repository_name(string url, string expected)
    {
        Assert.Equal(expected, GitHubRepositoryReference.Parse(url)?.Name);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not a url")]
    [InlineData("git@github.com:forge-fleet/forge-fleet.git")]
    [InlineData("http://github.com/forge-fleet/forge-fleet")]
    [InlineData("https://github.com/forge-fleet")]
    [InlineData("https://github.com/forge-fleet/forge-fleet/tree/main")]
    [InlineData("https://github.com/forge-fleet/forge-fleet?x=1")]
    [InlineData("https://github.com/forge-fleet/forge-fleet#readme")]
    [InlineData("https://github.com/../forge-fleet")]
    public void Anything_else_is_refused_rather_than_guessed(string? url)
    {
        Assert.Null(GitHubRepositoryReference.Parse(url));
    }
}
