using ForgeFleet.Contracts.Runtime;
using ForgeFleet.ControlPlaneClients;
using ForgeFleet.Shared;
using ForgeFleet.Supervisor;

var builder = Host.CreateApplicationBuilder(args);
builder.Configuration.AddLocalSettingsFile();

var options = SupervisorControlPlaneOptions.Bind(builder.Configuration);
var runtimeOptions = SupervisorRuntimeOptions.Bind(builder.Configuration);

// A Supervisor that cannot reach the Control Plane cannot report the run it starts, and a run the platform does not
// see as running is one nobody can end. Refuse to start instead of idling, exactly as the Worker does.
// SPEC §19 LC-09.
if (string.IsNullOrWhiteSpace(options.BaseUrl) || string.IsNullOrWhiteSpace(options.Token))
{
    throw new InvalidOperationException(
        "Supervisor:ControlPlane:BaseUrl and Supervisor:ControlPlane:Token are required; a Supervisor that cannot reach the Control Plane must not start and pretend to take work (SPEC §19 LC-09). Set them in src/ForgeFleet.Supervisor/appsettings.local.json.");
}

if (options.HeartbeatInterval <= TimeSpan.Zero || options.PollInterval <= TimeSpan.Zero)
{
    throw new InvalidOperationException("Supervisor:ControlPlane poll and heartbeat intervals must be positive.");
}

builder.Services.AddSingleton(options);
builder.Services.AddSingleton(runtimeOptions);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddHttpClient<IWorkerClient, ControlPlaneWorkerClient>();
builder.Services.AddHttpClient<ILeaseClient, ControlPlaneLeaseClient>();
builder.Services.AddHttpClient<ICommandClient, ControlPlaneCommandClient>();
builder.Services.AddHttpClient<IRunStartClient, ControlPlaneRunStartClient>();

// The adapter is config-selected and never silently replaced. The fake remains the default for local development and
// contract tests; the Pi adapter speaks the real RPC protocol when Supervisor:Runtime:Adapter is Pi. An unknown value
// has already been refused by SupervisorRuntimeOptions.Bind. SPEC §16.7.
if (string.Equals(runtimeOptions.Adapter, SupervisorRuntimeOptions.PiAdapter, StringComparison.Ordinal))
{
    builder.Services.AddSingleton<IAgentRuntime, PiRpcAgentRuntime>();
}
else
{
    builder.Services.AddSingleton<IAgentRuntime, FakeAgentRuntime>();
}
builder.Services.AddSingleton<IAgentRunHost, AgentSupervisor>();

builder.Services.AddHostedService(sp => new SupervisorLoop(
    sp.GetRequiredService<ILeaseClient>(),
    sp.GetRequiredService<IRunStartClient>(),
    sp.GetRequiredService<ICommandClient>(),
    sp.GetRequiredService<IWorkerClient>(),
    sp.GetRequiredService<IAgentRunHost>(),
    sp.GetRequiredService<WorkerControlPlaneOptions>(),
    sp.GetRequiredService<TimeProvider>(),
    sp.GetRequiredService<ILogger<SupervisorLoop>>()));

var host = builder.Build();
await host.RunAsync();
