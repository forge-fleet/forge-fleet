using ForgeFleet.ControlPlane.Auth;
using ForgeFleet.ControlPlane.Persistence;

namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// Which host command a process was started as. The rule is that the verb is the first argument: an earlier
/// <c>Array.IndexOf</c> made <c>users create --username migrate</c> look like a <c>migrate</c> invocation, and because
/// <c>migrate</c> is dispatched before <c>users</c> that command printed "migrations applied" and created no user. A bare
/// verb must also be recognised, or <c>token</c> with no arguments started the API server instead of printing usage.
/// ADR-0003, ADR-0047.
/// </summary>
public sealed class VerbDispatchTests
{
    [Theory]
    [InlineData("migrate")]
    [InlineData("--", "migrate")]
    public void TheVerbIsRecognizedInFirstPosition(params string[] args) =>
        Assert.True(MigrateCommand.IsInvocation(args));

    [Fact]
    public void AVerbInAValuePositionIsNotAnInvocation()
    {
        // This is the regression: the word appeared as a value and the dispatch matched it.
        Assert.False(MigrateCommand.IsInvocation(["users", "create", "--username", "migrate"]));
        Assert.False(MigrateCommand.IsInvocation(["token", "--actor-id", "migrate"]));
    }

    [Theory]
    [InlineData("token")]
    [InlineData("users")]
    [InlineData("migrate")]
    public void ABareVerbIsStillAnInvocation(string verb)
    {
        // A bare verb must reach the command so it prints its usage, not the API server's startup.
        Assert.True(CommandLine.IsVerb([verb], verb));
    }

    [Fact]
    public void TheVerbMayFollowADoubleDash()
    {
        // The .NET host may pass `--` before the verb; the command skips it rather than treating it as the verb.
        Assert.True(CommandLine.IsVerb(["--", "token"], "token"));
    }

    [Fact]
    public void ANonVerbIsNotAnInvocation() => Assert.False(CommandLine.IsVerb(["serve"], "token"));
}
