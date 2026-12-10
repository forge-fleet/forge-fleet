using System.Text;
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

// A token file wins over an environment variable, and wins for the same reason the Supervisor reads one: a Secret
// projected as a file is not in /proc/<pid>/environ, cannot be inherited by a child, and appears in no `docker inspect`.
// The in-cluster Worker always uses this path; a developer sets Token in appsettings.local.json instead. A path that does
// not exist throws here rather than starting with no credential. SPEC §17 SEC-06.
if (!string.IsNullOrWhiteSpace(options.TokenFile))
{
    var token = await File.ReadAllTextAsync(options.TokenFile, Encoding.UTF8);
    options.Token = token.Trim();
}

// A worker with no Control Plane and no token can only idle, which looks like health while taking
// no work. Refuse to start instead, so a misconfigured worker fails loudly. SPEC §19 LC-09.
if (string.IsNullOrWhiteSpace(options.BaseUrl) || string.IsNullOrWhiteSpace(options.Token))
{
    throw new InvalidOperationException(
        "Worker:ControlPlane:BaseUrl and Worker:ControlPlane:Token (or TokenFile) are required; a worker that cannot reach the Control Plane must not start and pretend to take work (SPEC §19 LC-09). Set them in src/ForgeFleet.Worker/appsettings.local.json or mount a token file.");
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
        WorkspaceOptions.SatisfiesEnabledRequirements,
        WorkspaceOptions.EnabledRequirementsMessage)
    .ValidateOnStart();
builder.Services.AddSingleton(static sp => sp.GetRequiredService<IOptions<WorkspaceOptions>>().Value);
// The agent section is validated at startup for the same reason the workspace is: a configured but tag-only image is
// refused here rather than becoming an attempt that runs something nobody pinned. SPEC §19, SEC-08.
builder.Services
    .AddOptions<WorkspaceAgentOptions>()
    .Bind(builder.Configuration.GetSection(WorkspaceAgentOptions.SectionName))
    .Validate(
        WorkspaceAgentOptions.SatisfiesEnabledRequirements,
        "Worker:Workspace:Agent with Enabled=true requires a digest-pinned Image (name@sha256:...).")
    .ValidateOnStart();
builder.Services.AddSingleton(static sp => sp.GetRequiredService<IOptions<WorkspaceAgentOptions>>().Value);
builder.Services.AddSingleton(static sp => new WorkspaceTemplate(
    sp.GetRequiredService<WorkspaceOptions>(),
    sp.GetRequiredService<WorkspaceAgentOptions>()));
builder.Services.AddSingleton<IWorkspaceCluster>(static sp => new KubernetesWorkspaceCluster(
    KubernetesWorkspaceCluster.CreateClient(),
    sp.GetRequiredService<WorkspaceOptions>(),
    sp.GetRequiredService<ILogger<KubernetesWorkspaceCluster>>()));
builder.Services.AddSingleton<WorkspaceProvisioner>();
builder.Services.AddSingleton<WorkspaceCleanupService>();
builder.Services.AddSingleton<WorkspaceReconciler>();

builder.Services.AddHostedService(static sp =>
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
