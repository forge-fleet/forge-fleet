using ForgeFleet.Contracts.Runtime;
using ForgeFleet.Supervisor;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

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
        Assert.Equal(TimeSpan.FromSeconds(30), options.CommandTimeout);
        Assert.Equal(TimeSpan.FromSeconds(5), options.ShutdownGrace);
        Assert.Equal(TimeSpan.FromSeconds(30), options.SteerTimeout);
        Assert.Equal(PiRpcJsonLineReader.DefaultMaxRecordBytes, options.MaxRecordBytes);
        Assert.False(options.Steering.Enabled);
        Assert.Equal(TimeSpan.FromSeconds(2), options.Steering.ProbeTimeout);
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
            ("Supervisor:Runtime:CommandTimeout", "00:00:07"),
            ("Supervisor:Runtime:ShutdownGrace", "00:00:03"),
            ("Supervisor:Runtime:SteerTimeout", "00:00:11"),
            ("Supervisor:Runtime:Steering:Enabled", "true"),
            ("Supervisor:Runtime:Steering:Endpoint", "http://127.0.0.1:43123"),
            ("Supervisor:Runtime:Steering:KeyHeader", "X-Test-Steer-Key"),
            ("Supervisor:Runtime:Steering:ProbeTimeout", "00:00:01"),
            ("Supervisor:Runtime:MaxRecordBytes", "1048576"));

        var options = SupervisorRuntimeOptions.Bind(configuration);

        Assert.Equal(SupervisorRuntimeOptions.PiAdapter, options.Adapter);
        Assert.Equal("/workspace/run", options.WorkspacePath);
        Assert.Equal("http://gateway.test/v1", options.GatewayBaseUrl);
        Assert.Equal("the-provider", options.Provider);
        Assert.Equal("the-model", options.Model);
        Assert.Equal(TimeSpan.FromSeconds(9), options.StartTimeout);
        Assert.Equal(TimeSpan.FromSeconds(7), options.CommandTimeout);
        Assert.Equal(TimeSpan.FromSeconds(3), options.ShutdownGrace);
        Assert.Equal(TimeSpan.FromSeconds(11), options.SteerTimeout);
        Assert.True(options.Steering.Enabled);
        Assert.Equal("http://127.0.0.1:43123", options.Steering.Endpoint);
        Assert.Equal("X-Test-Steer-Key", options.Steering.KeyHeader);
        Assert.Equal(TimeSpan.FromSeconds(1), options.Steering.ProbeTimeout);
        Assert.Equal(1048576, options.MaxRecordBytes);
    }

    [Fact]
    public void ThePiRpcSpelling_SelectsPi()
    {
        var options = SupervisorRuntimeOptions.Bind(Configured(("Supervisor:Runtime:Adapter", "PiRpc")));

        Assert.Equal(SupervisorRuntimeOptions.PiAdapter, options.Adapter);
    }

    [Fact]
    public void TheCatalog_ResolvesEveryRegisteredName_ToAnAgentRuntimeImplementation()
    {
        var names = SupervisorRuntimeAdapterCatalog.Names();

        Assert.Contains(SupervisorRuntimeOptions.FakeAdapter, names);
        Assert.Contains(SupervisorRuntimeOptions.PiAdapter, names);

        foreach (var name in names)
        {
            var implementation = SupervisorRuntimeAdapterCatalog.ImplementationTypeFor(name);

            Assert.True(typeof(IAgentRuntime).IsAssignableFrom(implementation));
            Assert.False(implementation.IsAbstract);
            Assert.False(implementation.IsInterface);
        }
    }

    [Fact]
    public void TheCatalog_RegistersTheSelectedAdapterAsIAgentRuntime()
    {
        var services = new ServiceCollection();
        services.AddSingleton(new SupervisorRuntimeOptions { Adapter = SupervisorRuntimeOptions.PiAdapter });
        services.AddLogging();

        SupervisorRuntimeAdapterCatalog.Register(services, SupervisorRuntimeOptions.PiAdapter);

        using var provider = services.BuildServiceProvider();
        Assert.IsType<PiRpcAgentRuntime>(provider.GetRequiredService<IAgentRuntime>());
    }

    [Fact]
    public void ThePiRpcAlias_ResolvesToThePiImplementation()
    {
        var implementation = SupervisorRuntimeAdapterCatalog.ImplementationTypeFor("PiRpc");

        Assert.Equal(typeof(PiRpcAgentRuntime), implementation);
    }

    [Fact]
    public void AnUnsetTransport_IsTheChildProcess_AndAnUnknownOneIsRefused()
    {
        // An existing host that names no transport must keep starting Pi as its child. A value that is neither name is a
        // refusal, not a silent fall back to the child: a Supervisor that believes it is on the bridge but started a
        // child would report on the wrong process. ADR-0045.
        Assert.Equal(SupervisorRuntimeOptions.TransportProcess, SupervisorRuntimeOptions.Bind(Configured()).Transport);

        Assert.Equal(
            SupervisorRuntimeOptions.TransportBridge,
            SupervisorRuntimeOptions.Bind(Configured(("Supervisor:Runtime:Transport", "bridge"))).Transport);

        var exception = Assert.Throws<InvalidOperationException>(() =>
            SupervisorRuntimeOptions.Bind(Configured(("Supervisor:Runtime:Transport", "loopback"))));
        Assert.Contains("Unknown Supervisor:Runtime:Transport", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheBridgeTransport_RequiresAbsoluteSharedVolumePaths()
    {
        // The bridge hands a path to a process in another container. A relative one names nothing Pi can open, so it is
        // refused before the host starts rather than at the first session. ADR-0045.
        var relativeVolume = Assert.Throws<InvalidOperationException>(() =>
            SupervisorRuntimeOptions.Bind(Configured(
                ("Supervisor:Runtime:Transport", "Bridge"),
                ("Supervisor:Runtime:SharedVolumePath", "relative/path"))));
        Assert.Contains("must be an absolute path", relativeVolume.Message, StringComparison.Ordinal);

        // Both halves are checked, not just the volume: a relative agent root names nothing Pi can open either.
        var relativeAgent = Assert.Throws<InvalidOperationException>(() =>
            SupervisorRuntimeOptions.Bind(Configured(
                ("Supervisor:Runtime:Transport", "Bridge"),
                ("Supervisor:Runtime:SharedVolumePath", "/run/shared"),
                ("Supervisor:Runtime:AgentDirectoryPath", "agent"))));
        Assert.Contains("must be an absolute path", relativeAgent.Message, StringComparison.Ordinal);

        // The shipped defaults are absolute and are what an unconfigured bridge host uses.
        var defaults = SupervisorRuntimeOptions.Bind(Configured(("Supervisor:Runtime:Transport", "Bridge")));
        Assert.Equal("/var/run/forge-fleet/agent", defaults.SharedVolumePath);
        Assert.Equal("/var/run/forge-fleet/agent", defaults.AgentDirectoryPath);

        var options = SupervisorRuntimeOptions.Bind(Configured(
            ("Supervisor:Runtime:Transport", "Bridge"),
            ("Supervisor:Runtime:SharedVolumePath", "/run/shared"),
            ("Supervisor:Runtime:AgentDirectoryPath", "/agent")));
        Assert.Equal("/run/shared", options.SharedVolumePath);
        Assert.Equal("/agent", options.AgentDirectoryPath);
    }

    [Fact]
    public void AnUnknownAdapter_IsRefused_NotReplacedByTheFake()
    {
        var exception = Assert.Throws<InvalidOperationException>(() =>
            SupervisorRuntimeOptions.Bind(Configured(("Supervisor:Runtime:Adapter", "something-else"))));

        Assert.Contains("Unknown Supervisor:Runtime:Adapter", exception.Message, StringComparison.Ordinal);
        Assert.Contains("'Fake'", exception.Message, StringComparison.Ordinal);
        Assert.Contains("'Pi'", exception.Message, StringComparison.Ordinal);
    }
}
