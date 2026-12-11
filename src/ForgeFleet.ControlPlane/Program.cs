using System.Text.Json.Serialization;
using ForgeFleet.ControlPlane;
using ForgeFleet.ControlPlane.AgentRuns;
using ForgeFleet.ControlPlane.Audit;
using ForgeFleet.ControlPlane.Auth;
using ForgeFleet.ControlPlane.Authorization;
using ForgeFleet.ControlPlane.Deliveries;
using ForgeFleet.ControlPlane.Events;
using ForgeFleet.ControlPlane.GitHub;
using ForgeFleet.ControlPlane.Leases;
using ForgeFleet.ControlPlane.Observability;
using ForgeFleet.ControlPlane.Persistence;
using ForgeFleet.ControlPlane.Projects;
using ForgeFleet.ControlPlane.Tasks;
using ForgeFleet.ControlPlane.Workers;
using ForgeFleet.ControlPlane.Workspaces;
using ForgeFleet.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);
builder.Configuration.AddLocalSettingsFile();

// Results.Problem writes through IProblemDetailsService, and several endpoints answer with a problem body.
// Registering it explicitly makes that writer the host's rather than an implicit default, so a test that
// boots a bare context supplies the same one. SPEC §12.3.
builder.Services.AddProblemDetails();

// The SPEC §12.3 examples use string enum values ("Steer", "Accepted"); without this converter
// System.Text.Json would only accept numbers, so the documented wire shape would fail.
builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));

// Authentication and authorization: the Development bearer scheme, the named capability policies, and the refusal body
// a client branches on. ADR-0003, ADR-0031, ADR-0048.
builder.AddControlPlaneAuthorization();

// The console sign-in: the Identity user store, its policy, and the limiter. The registration is a block of its own so
// this file stays the wiring a reader can scan; the reasons live where the types are. ADR-0003, ADR-0047, ADR-0048.
builder.AddConsoleSignIn();

builder.Services.AddSingleton(TimeProvider.System);

// The two outbound credential clients. Each owns its options, its client, and the disabled branch, so the composition
// root names the part rather than describing how it is built. ADR-0039, ADR-0026.
builder.AddTrustedClients();

builder.Services.AddDbContext<ControlPlaneDbContext>(options =>
    options
        .UseNpgsql(
            builder.Configuration.GetConnectionString("ControlPlane"),
            // One database holds a schema per service, and each schema owns its own migration
            // history. Without this, EF keeps the history in public and two contexts share it.
            npgsql => npgsql.MigrationsHistoryTable("__EFMigrationsHistory", ControlPlaneDbContext.Schema)));
// The graceful window a Finalize/Cancel uses when its command carries none. Policy owns the value, so
// it is configuration rather than a constant inside the applier. SPEC §11.2, §16.5.
builder.Services
    .AddOptions<LifecycleOptions>()
    .Bind(builder.Configuration.GetSection(LifecycleOptions.SectionName))
    .Validate(
        options => options.DefaultGracePeriod > TimeSpan.Zero,
        "ControlPlane:Lifecycle:DefaultGracePeriod must be positive, or a finalizing run could never be forced to stop.")
    .ValidateOnStart();
// A project is what a run is bound to, and its owner is the membership a token is proved against.
// SPEC §10, §9.1, ADR-0030.
builder.Services.AddScoped<IProjectStore, PostgresProjectStore>();

// Task intake: the durable, versioned work item a run later executes. The instruction is stored as
// untrusted text and never executed by this service. SPEC §11.1, §11.4.
builder.Services.AddScoped<ITaskStore, PostgresTaskStore>();
builder.Services.AddScoped<IAgentRunStore>(sp => new PostgresAgentRunStore(
    sp.GetRequiredService<ControlPlaneDbContext>(),
    sp.GetRequiredService<ILogger<PostgresAgentRunStore>>(),
    sp.GetRequiredService<ILifecycleGatewayClient>(),
    sp.GetRequiredService<IOptions<LifecycleOptions>>().Value,
    sp.GetRequiredService<IGitHubCredentialClient>()));

// The services one command submission needs, grouped so the endpoint signature stays within the
// analyzer's parameter budget. The container builds it from the record's constructor, so no factory
// repeats the dependency list. SPEC §12.3.
builder.Services.AddScoped<CommandSubmissionServices>();

// A lease is what makes Pending -> Starting reachable: the Worker claims one, renews it while it
// holds the run, and gives it up on shutdown. SPEC §11.3, ADR-0021.
builder.Services
    .AddOptions<LeaseOptions>()
    .Bind(builder.Configuration.GetSection(LeaseOptions.SectionName))
    .Validate(
        options => options.LeaseDuration > TimeSpan.Zero,
        "ControlPlane:Lease:LeaseDuration must be positive, or every granted lease would be born lapsed.");
builder.Services.AddScoped<ILeaseStore>(sp => new PostgresLeaseStore(
    sp.GetRequiredService<ControlPlaneDbContext>(),
    sp.GetRequiredService<IOptions<LeaseOptions>>(),
    sp.GetRequiredService<ILogger<PostgresLeaseStore>>(),
    sp.GetRequiredService<ILifecycleGatewayClient>(),
    sp.GetRequiredService<IGitHubCredentialClient>()));

// The Supervisor reports that the runtime is up, which is the only caller of Starting -> Running. It writes no
// event: the per-run vocabulary has no name for "the runtime started" (ADR-0029). SPEC §11.2, §11.3.
builder.Services.AddScoped<IRunStartStore, PostgresRunStartStore>();

// The Supervisor reports the adapter's terminal result, which is the only caller of Running -> Finalizing ->
// Finished with an outcome. The transition and its RunFinished event commit together. SPEC §11.2, §11.4, ADR-0023.
builder.Services.AddScoped<IRunFinishStore, PostgresRunFinishStore>();

// A worker is a row, not just a token subject: it registers, heartbeats, and can be refused work.
// A lease claim is gated on that readiness, so the platform never offers a run to a worker it cannot
// vouch for. SPEC §10, §19, ADR-0025.
builder.Services
    .AddOptions<WorkerOptions>()
    .Bind(builder.Configuration.GetSection(WorkerOptions.SectionName))
    .Validate(
        options => options.HeartbeatTimeout > TimeSpan.Zero,
        "ControlPlane:Worker:HeartbeatTimeout must be positive, or every registration would be born stale.");
builder.Services.AddScoped<IWorkerStore, PostgresWorkerStore>();

// Command delivery: the worker pulls the commands for a run it leases and reports back what it
// received. This makes SPEC §16.4 steps 1-2 real; acting on the command is a later step. ADR-0022.
builder.Services.AddScoped<ICommandDeliveryStore, PostgresCommandDeliveryStore>();

// A run's durable history: the platform's own record of what happened, read per request with no
// in-process buffer. The writers in this service append to it in their own transaction. ADR-0011, ADR-0023.
builder.Services.AddScoped<IAgentEventStore, PostgresAgentEventStore>();

// The two background passes: the event-retention sweep and the run reconciler. Each is policy with its own option bag,
// its own store, and its own on/off switch, so a host that disables one does not lose the registration of the other.
// ADR-0027, ADR-0042.
builder.AddBackgroundSweeps();

// The Worker creates the per-attempt namespace and deletes it; the Control Plane records what it reports,
// so WorkspaceId and CleanupStatus are the platform's record rather than an assumption. A provisioned
// run's cleanup is the Worker's, not the deadline reconciler's. SPEC §11.2, §16.8, LC-13, ADR-0028.
builder.Services.AddScoped<IWorkspaceStore, PostgresWorkspaceStore>();

// Every authorization decision is recorded, the allow as well as the refusal: a refusal commits on its
// own because the handler it refused never ran, and an allow commits inside the handler's transaction
// with the change it authorized. LC-08, SPEC §9.1, §10.
builder.Services.AddScoped<IAuditStore, PostgresAuditStore>();

// Observability: every metric is a read over a durable table (never a counter on a singleton), and tracing
// decorates the request span with the allowlisted correlation attributes. SPEC §16.11, §19.2.
builder.Services.AddScoped<IMetricsStore, PostgresMetricsStore>();
builder.Services.AddControlPlaneObservability(
    builder.Configuration.GetSection(ObservabilityOptions.SectionName).Get<ObservabilityOptions>()
        ?? new ObservabilityOptions());
builder.Services.AddScoped<IAuthorizationAudit, PostgresAuthorizationAudit>();

var app = builder.Build();

// The Control Plane image carries the SPA's build output in wwwroot, so the console and the API share an origin
// and the browser sends the bearer token to the same host it loaded the page from. In Development Vite serves
// the same files instead. A missing wwwroot is an API-only host, not an error.
app.UseDefaultFiles();
app.UseStaticFiles();

app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();
app.UseMiddleware<CommandCapabilityMiddleware>();

app.MapGet("/healthz", () => Results.Ok(new { status = "ok" }));
app.MapMetricsEndpoint();

app.MapProjectEndpoints();
app.MapLoginEndpoints();
app.MapTaskEndpoints();
app.MapTaskListEndpoints();
app.MapAgentRunEndpoints();
app.MapAgentRunListEndpoints();
app.MapAgentRunCommandEndpoints();
app.MapCommandPermissionEndpoints();
app.MapWorkerEndpoints();
app.MapWorkerListEndpoints();
app.MapLeaseEndpoints();
app.MapRunStartEndpoints();
app.MapRunFinishEndpoints();
app.MapCommandDeliveryEndpoints();
app.MapCommandListEndpoints();
app.MapAgentRunEventEndpoints();
app.MapWorkspaceEndpoints();
app.MapAuditEventEndpoints();

// Keep an unknown API path an API 404 rather than the SPA's index page. Mapped endpoints win over the fallback,
// so this only catches the paths no endpoint claims.
app.MapFallback(
    "/v1/{**path}",
    (string path) => Results.Problem(
        title: "Not found",
        detail: $"No API route matches '/v1/{path}'.",
        statusCode: StatusCodes.Status404NotFound));
app.MapFallbackToFile("index.html");

// Host verbs run before the host starts; they are commands, not endpoints. `migrate` is the ordered migration step a
// deployment runs before the API serves, and it must be reachable without the host's startup migration racing a second
// replica. `users` and `token` manage the credentials a Development install issues. ADR-0003, ADR-0004, ADR-0046, ADR-0047.
if (MigrateCommand.IsInvocation(args))
{
    return MigrateCommand.Run(app.Services);
}

if (UsersCommand.IsInvocation(args))
{
    return await UsersCommand.RunAsync(args, app.Services);
}

if (TokenCommand.IsInvocation(args))
{
    return TokenCommand.Run(args, app.Services.GetRequiredService<IAccessTokenIssuer>());
}

app.InitializeDatabase();
await app.SeedUserAsync();

await app.RunAsync();
return 0;

public partial class Program
{
    /// <summary>Explicit ctor so the type is a class rather than a utility bag (S1118).</summary>
    protected Program()
    {
    }
}
