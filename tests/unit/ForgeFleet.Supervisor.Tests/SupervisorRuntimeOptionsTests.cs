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
    public void AnUnknownAdapter_IsRefused_NotReplacedByTheFake()
    {
        var exception = Assert.Throws<InvalidOperationException>(() =>
            SupervisorRuntimeOptions.Bind(Configured(("Supervisor:Runtime:Adapter", "something-else"))));

        Assert.Contains("Unknown Supervisor:Runtime:Adapter", exception.Message, StringComparison.Ordinal);
        Assert.Contains("'Fake'", exception.Message, StringComparison.Ordinal);
        Assert.Contains("'Pi'", exception.Message, StringComparison.Ordinal);
    }
}
