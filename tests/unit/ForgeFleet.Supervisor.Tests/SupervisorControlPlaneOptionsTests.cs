using ForgeFleet.Supervisor;
using Microsoft.Extensions.Configuration;

namespace ForgeFleet.Supervisor.Tests;

/// <summary>
/// Proves the Supervisor reads the section its shipped files and its own error message name. Binding
/// <c>Worker:ControlPlane</c> instead would start the host only when an operator moved the values to a section the
/// Supervisor does not document — the failure that made a correctly configured process refuse to start.
/// SPEC §19, ADR-0003.
/// </summary>
public sealed class SupervisorControlPlaneOptionsTests
{
    private static IConfiguration Configured(params (string Key, string Value)[] settings) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(settings.Select(s => new KeyValuePair<string, string?>(s.Key, s.Value)))
            .Build();

    [Fact]
    public void TheSupervisorOwnSection_IsBound()
    {
        var configuration = Configured(
            ("Supervisor:ControlPlane:BaseUrl", "http://control-plane.test"),
            ("Supervisor:ControlPlane:Token", "token"),
            ("Supervisor:ControlPlane:WorkerId", "supervisor-a"),
            ("Supervisor:ControlPlane:PollInterval", "00:00:07"));

        var options = SupervisorControlPlaneOptions.Bind(configuration);

        Assert.Equal("http://control-plane.test", options.BaseUrl);
        Assert.Equal("token", options.Token);
        Assert.Equal("supervisor-a", options.WorkerId);
        Assert.Equal(TimeSpan.FromSeconds(7), options.PollInterval);
    }

    [Fact]
    public void TheWorkerSection_IsNotRead()
    {
        // The values under Worker:ControlPlane belong to the Worker; a Supervisor bound to them would start only by
        // accident of a section it does not document, and would then use the Worker's default id against its own token.
        var configuration = Configured(
            ("Worker:ControlPlane:BaseUrl", "http://control-plane.test"),
            ("Worker:ControlPlane:Token", "token"));

        var options = SupervisorControlPlaneOptions.Bind(configuration);

        Assert.Null(options.BaseUrl);
        Assert.Null(options.Token);
    }

    [Fact]
    public void AnEmptyConfiguration_YieldsDefaults()
    {
        var options = SupervisorControlPlaneOptions.Bind(Configured());

        // The startup check, not this binding, is what refuses to start; an absent section must not throw here.
        Assert.Null(options.BaseUrl);
    }
}

/// <summary>
/// The token file is the Supervisor image's documented credential path: a mounted Secret read once at startup beats an
/// environment variable, which any process with the same uid can read from <c>/proc/&lt;pid&gt;/environ</c> and which a
/// child inherits. SPEC §17 SEC-06.
/// </summary>
public sealed class SupervisorControlPlaneTokenFileTests
{
    [Fact]
    public void ATokenFile_IsReadAndTrimmed_AndWinsOverTheEnvironmentValue()
    {
        var path = Path.Combine(Path.GetTempPath(), $"forge-fleet-token-{Guid.NewGuid():N}");
        File.WriteAllText(path, "  from-the-file\n");

        try
        {
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(
                [
                    new KeyValuePair<string, string?>("Supervisor:ControlPlane:Token", "from-the-environment"),
                    new KeyValuePair<string, string?>("Supervisor:ControlPlane:TokenFile", path),
                ])
                .Build();

            var options = SupervisorControlPlaneOptions.Bind(configuration);

            Assert.Equal("from-the-file", options.Token);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void AMissingTokenFile_Throws_RatherThanStartingWithoutACredential()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
            [
                new KeyValuePair<string, string?>(
                    "Supervisor:ControlPlane:TokenFile",
                    Path.Combine(Path.GetTempPath(), $"absent-{Guid.NewGuid():N}")),
            ])
            .Build();

        Assert.ThrowsAny<IOException>(() => SupervisorControlPlaneOptions.Bind(configuration));
    }
}
