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
builder.Services.AddHttpClient<IRunFinishClient, ControlPlaneRunFinishClient>();

// The adapter is config-selected and never silently replaced. The fake remains the default for local development and
// contract tests; a real adapter is selected by its registered name. The catalog is the only composition point, so
// adding an engine does not add another branch here. An unknown value has already been refused by
// SupervisorRuntimeOptions.Bind. SPEC §16.7.
SupervisorRuntimeAdapterCatalog.Register(builder.Services, runtimeOptions.Adapter);
builder.Services.AddSingleton<IAgentRunHost, AgentSupervisor>();

builder.Services.AddHostedService(static sp => new SupervisorLoop(
    sp.GetRequiredService<ILeaseClient>(),
    sp.GetRequiredService<IRunStartClient>(),
    sp.GetRequiredService<IRunFinishClient>(),
    sp.GetRequiredService<ICommandClient>(),
    sp.GetRequiredService<IWorkerClient>(),
    sp.GetRequiredService<IAgentRunHost>(),
    sp.GetRequiredService<WorkerControlPlaneOptions>(),
    sp.GetRequiredService<TimeProvider>(),
    sp.GetRequiredService<ILogger<SupervisorLoop>>()));

var host = builder.Build();
await host.RunAsync();
