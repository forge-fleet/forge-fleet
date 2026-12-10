using ForgeFleet.ControlPlane.Auth;

namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// The one rule that decides whether <c>appsettings.local.json</c> is a configuration source. The stack exports
/// <c>FORGEFLEET_DEV_STACK=1</c> and supplies every setting as an environment variable, so the file must not load
/// there — otherwise a stale local file would silently win over the stack and the two runs would drift. ADR-0046.
/// </summary>
public sealed class LocalSettingsStackTests
{
    [Theory]
    [InlineData("Development", null, true)]
    [InlineData("development", null, true)]
    [InlineData("Development", "1", false)]
    [InlineData("Development", "0", true)]
    [InlineData("Production", null, false)]
    [InlineData("Staging", "1", false)]
    public void The_file_loads_only_for_a_development_host_outside_the_stack(
        string environment,
        string? stackMarker,
        bool expected)
    {
        Assert.Equal(expected, Shared.LocalSettingsFileExtensions.ShouldLoad(environment, stackMarker));
    }

    /// <summary>
    /// The bootstrap seed and the host's startup validation share one predicate, so a seeded user cannot be one the
    /// host refuses to start on.
    /// </summary>
    [Fact]
    public void A_usable_user_has_no_problem_and_an_unusable_one_names_it()
    {
        Assert.Null(UserRules.ProblemWith(
            "local-operator", "secret", "local-operator", 1, UserRules.DefaultCapabilities));

        var problem = UserRules.ProblemWith(
            "local-operator", "secret", "local-operator", 1, ["steer", "not-a-capability"]);
        Assert.Contains("not-a-capability", problem, StringComparison.Ordinal);
    }
}
