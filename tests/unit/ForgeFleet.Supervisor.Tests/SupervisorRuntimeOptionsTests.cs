using ForgeFleet.Supervisor;
using Microsoft.Extensions.Configuration;

namespace ForgeFleet.Supervisor.Tests;

/// <summary>
/// Proves the adapter is selected by the documented section and that an unknown value is a refusal, not the fake by
/// another name. A silent fallback would let a host report the Pi contract while running no Pi process. SPEC §16.7.
/// </summary>
public sealed class SupervisorRuntimeOptionsTests
{
    private static IConfiguration Configured(params (string Key, string Value)[] settings) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(settings.Select(s => new KeyValuePair<string, string?>(s.Key, s.Value)))
            .Build();

    [Fact]
    public void AnEmptySection_SelectsTheFake_AndKeepsTheProtocolDefaults()
    {
        var options = SupervisorRuntimeOptions.Bind(Configured());

        Assert.Equal(SupervisorRuntimeOptions.FakeAdapter, options.Adapter);
        Assert.Equal("forge-fleet", options.Provider);
        Assert.Equal("pi", options.Executable);
        Assert.Equal(TimeSpan.FromSeconds(30), options.StartTimeout);
        Assert.Equal(TimeSpan.FromSeconds(5), options.ShutdownGrace);
    }

    [Fact]
    public void TheSupervisorRuntimeSection_IsBound_ForPi()
    {
        var configuration = Configured(
            ("Supervisor:Runtime:Adapter", "pi"),
            ("Supervisor:Runtime:WorkspacePath", "/workspace/run"),
            ("Supervisor:Runtime:GatewayBaseUrl", "http://gateway.test/v1"),
            ("Supervisor:Runtime:Provider", "the-provider"),
            ("Supervisor:Runtime:Model", "the-model"),
            ("Supervisor:Runtime:StartTimeout", "00:00:09"),
            ("Supervisor:Runtime:ShutdownGrace", "00:00:03"));

        var options = SupervisorRuntimeOptions.Bind(configuration);

        Assert.Equal(SupervisorRuntimeOptions.PiAdapter, options.Adapter);
        Assert.Equal("/workspace/run", options.WorkspacePath);
        Assert.Equal("http://gateway.test/v1", options.GatewayBaseUrl);
        Assert.Equal("the-provider", options.Provider);
        Assert.Equal("the-model", options.Model);
        Assert.Equal(TimeSpan.FromSeconds(9), options.StartTimeout);
        Assert.Equal(TimeSpan.FromSeconds(3), options.ShutdownGrace);
    }

    [Fact]
    public void ThePiRpcSpelling_SelectsPi()
    {
        var options = SupervisorRuntimeOptions.Bind(Configured(("Supervisor:Runtime:Adapter", "PiRpc")));

        Assert.Equal(SupervisorRuntimeOptions.PiAdapter, options.Adapter);
    }

    [Fact]
    public void AnUnknownAdapter_IsRefused_NotReplacedByTheFake()
    {
        var exception = Assert.Throws<InvalidOperationException>(() =>
            SupervisorRuntimeOptions.Bind(Configured(("Supervisor:Runtime:Adapter", "something-else"))));

        Assert.Contains("Unknown Supervisor:Runtime:Adapter", exception.Message, StringComparison.Ordinal);
    }
}
