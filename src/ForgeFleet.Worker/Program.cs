using ForgeFleet.Shared;

using ForgeFleet.Worker;

var builder = Host.CreateApplicationBuilder(args);
builder.Configuration.AddLocalSettingsFile();

var options = builder.Configuration
    .GetSection(WorkerControlPlaneOptions.SectionName)
    .Get<WorkerControlPlaneOptions>()
    ?? new WorkerControlPlaneOptions();

// A worker with no Control Plane and no token can only idle, which looks like health while taking
// no work. Refuse to start instead, so a misconfigured worker fails loudly. SPEC §19 LC-09.
if (string.IsNullOrWhiteSpace(options.BaseUrl) || string.IsNullOrWhiteSpace(options.Token))
{
    throw new InvalidOperationException(
        "Worker:ControlPlane:BaseUrl and Worker:ControlPlane:Token are required; a worker that cannot reach the Control Plane must not start and pretend to take work (SPEC §19 LC-09). Set them in src/ForgeFleet.Worker/appsettings.local.json.");
}

if (options.HeartbeatInterval <= TimeSpan.Zero || options.PollInterval <= TimeSpan.Zero)
{
    throw new InvalidOperationException("Worker:ControlPlane poll and heartbeat intervals must be positive.");
}

builder.Services.AddSingleton(options);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddHttpClient<IWorkerClient, ControlPlaneWorkerClient>();
builder.Services.AddHttpClient<ILeaseClient, ControlPlaneLeaseClient>();
builder.Services.AddHttpClient<ICommandClient, ControlPlaneCommandClient>();
builder.Services.AddHostedService<WorkerLoop>();

var host = builder.Build();
await host.RunAsync();
