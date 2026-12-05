using ForgeFleet.ControlPlaneClients;
using ForgeFleet.Shared;
using ForgeFleet.Worker;
using Microsoft.Extensions.Options;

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
builder.Services.AddHttpClient<IWorkspaceControlPlaneClient, ControlPlaneWorkspaceClient>();

// The workspace reconciler is the Worker's first cluster-touching behaviour: it creates the per-attempt
// namespace, PVC, quota, and network policies from a fixed template and deletes them once the run is
// finished. Disabled by default so a Worker pointed only at a Control Plane does not need a cluster; when
// enabled, startup proves the cluster authority before registering or claiming. SPEC §16.8, §19, ADR-0028.
builder.Services
    .AddOptions<WorkspaceOptions>()
    .Bind(builder.Configuration.GetSection(WorkspaceOptions.SectionName))
    .Validate(
        workspace => !workspace.Enabled
            || (!string.IsNullOrWhiteSpace(workspace.StorageClass)
                && !string.IsNullOrWhiteSpace(workspace.PvcSize)
                && workspace.ReconcileInterval > TimeSpan.Zero
                && workspace.MaxCleanupPerPass > 0),
        "Worker:Workspace with Enabled=true requires StorageClass, PvcSize, a positive ReconcileInterval, and MaxCleanupPerPass.")
    .ValidateOnStart();
builder.Services.AddSingleton(sp => sp.GetRequiredService<IOptions<WorkspaceOptions>>().Value);
builder.Services.AddSingleton(sp => new WorkspaceTemplate(sp.GetRequiredService<WorkspaceOptions>()));
builder.Services.AddSingleton<IWorkspaceCluster>(sp => new KubernetesWorkspaceCluster(
    KubernetesWorkspaceCluster.CreateClient(),
    sp.GetRequiredService<WorkspaceOptions>(),
    sp.GetRequiredService<ILogger<KubernetesWorkspaceCluster>>()));
builder.Services.AddSingleton<WorkspaceProvisioner>();
builder.Services.AddSingleton<WorkspaceCleanupService>();
builder.Services.AddSingleton<WorkspaceReconciler>();

builder.Services.AddHostedService(sp =>
{
    // The workspace reconciler is only wired in when provisioning is enabled: a Worker with no cluster must
    // not attempt to prove authority it does not need. SPEC §19, ADR-0028.
    var workspaceOptions = sp.GetRequiredService<IOptions<WorkspaceOptions>>().Value;
    var reconciler = workspaceOptions.Enabled ? sp.GetRequiredService<WorkspaceReconciler>() : null;

    return new WorkerLoop(
        sp.GetRequiredService<ILeaseClient>(),
        sp.GetRequiredService<ICommandClient>(),
        sp.GetRequiredService<IWorkerClient>(),
        sp.GetRequiredService<WorkerControlPlaneOptions>(),
        sp.GetRequiredService<TimeProvider>(),
        sp.GetRequiredService<ILogger<WorkerLoop>>(),
        reconciler);
});

var host = builder.Build();
await host.RunAsync();
