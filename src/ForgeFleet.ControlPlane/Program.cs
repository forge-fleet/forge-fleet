using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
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
using ForgeFleet.ControlPlane.Reconciliation;
using ForgeFleet.ControlPlane.Tasks;
using ForgeFleet.ControlPlane.Workers;
using ForgeFleet.ControlPlane.Workspaces;
using ForgeFleet.Integrations;
using ForgeFleet.Shared;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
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

// Development uses locally issued JWTs so command identity still comes from a signed token. The console receives one
// as an HttpOnly cookie rather than a body field, so script cannot read it; the bearer handler validates it either way.
// Other environments stay fail-closed until a trusted production issuer is configured. SPEC §9.1, ADR-0048.
if (builder.Environment.IsDevelopment())
{
    builder.Services
        .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
        .AddJwtBearer(options => options.UseOperatorCookieSession());
}
else
{
    builder.Services.AddAuthentication();
}

// Capabilities are named policies, so a missing one is refused by the authorization pipeline with 403
// and an endpoint never keeps its own capability `if` that the next endpoint has to remember. SPEC §9.1, ADR-0031.
builder.Services.AddAuthorization(options =>
{
    foreach (var capability in ControlPlaneCapabilities.All)
    {
        options.AddPolicy(capability, policy =>
            policy.RequireAuthenticatedUser().AddRequirements(new CapabilityRequirement(capability)));
    }
});
builder.Services.AddSingleton<IAuthorizationHandler, CapabilityAuthorizationHandler>();

// A capability refusal keeps its name in the body: the framework's default 403 has none, and a client
// branches on `reason`/`capability` rather than on prose. The decision stays the pipeline's; this only
// decorates a failed CapabilityRequirement. SPEC §9.1, ADR-0031, ADR-0033.
builder.Services.AddSingleton<IAuthorizationMiddlewareResultHandler, CapabilityAuthorizationResultHandler>();
builder.Services.AddSingleton<ICommandCapabilityPolicy, CommandCapabilityPolicy>();

// The console signs in with a project-scoped token minted for a user in control_plane.users. The signing key is
// the Development key dotnet user-jwts owns, so the bearer pipeline above validates what this endpoint issues.
// Disabled by default, and the production issuer remains deferred rather than falling back to accept-all.
// ADR-0003, ADR-0047.
builder.Services
    .AddOptions<LoginOptions>()
    .Bind(builder.Configuration.GetSection(LoginOptions.SectionName))
    .Validate(
        options => !options.Enabled
            || (options.Lifetime > TimeSpan.Zero && !string.IsNullOrWhiteSpace(options.Audience)),
        "ControlPlane:Auth needs a positive Lifetime and a non-blank Audience when enabled.")
    .Validate(
        options => !options.Enabled || DevelopmentSigningKey.TryRead(builder.Configuration, out _),
        "ControlPlane:Auth:Enabled needs exactly one Development signing key under Authentication:Schemes:Bearer:SigningKeys. Run 'dotnet user-jwts key --reset --force', or mint a local token once, from the Control Plane project. ADR-0003.")
    .ValidateOnStart();

// The one user a fresh database may be seeded with, so someone can sign in before any user exists. It is written into
// users once; every later user is created by the `users` command. ADR-0047.
builder.Services
    .AddOptions<LoginBootstrapOptions>()
    .Bind(builder.Configuration.GetSection(LoginBootstrapOptions.SectionName))
    .Validate(
        options => string.IsNullOrWhiteSpace(options.Username)
            // The actor defaults to the username, which is what UserSeeding does; validating the raw null would
            // reject a seed the seeder would happily create. ADR-0047.
            || UserRules.ProblemWith(
                options.Username,
                options.Password,
                string.IsNullOrWhiteSpace(options.ActorId) ? options.Username : options.ActorId,
                options.ProjectId,
                options.Capabilities is { Count: > 0 } capabilities ? capabilities : UserRules.DefaultCapabilities) is null,
        "ControlPlane:Auth:Bootstrap needs a password, an actorId (or a username to default from), a positive projectId, and capabilities this build enforces.")
    .ValidateOnStart();
builder.Services.AddSingleton<IAccessTokenIssuer, DevelopmentAccessTokenIssuer>();
// A user is a row, not configuration: created and deleted at runtime, shared by every instance. ASP.NET Core Identity
// owns the password hash and the unique username; UserStore is a thin wrapper over UserManager. AGENTS rule 4,
// ADR-0047. AddIdentityCore adds no cookie scheme, so the API's bearer authentication is unaffected.
builder.Services
    .AddIdentityCore<User>()
    .AddEntityFrameworkStores<ControlPlaneDbContext>();
builder.Services.AddScoped<IUserStore, UserStore>();

// Identity's password policy is a length floor, not a character-class rule. A generated password here is 32
// characters from RandomNumberGenerator, so its entropy comes from length; requiring an uppercase letter or a symbol
// would only reject a strong generated value while adding nothing to a guess's cost. The floor still refuses a
// one-character password. ADR-0047.
builder.Services.Configure<IdentityOptions>(options =>
{
    options.Password.RequiredLength = 12;
    options.Password.RequireDigit = false;
    options.Password.RequireLowercase = false;
    options.Password.RequireUppercase = false;
    options.Password.RequireNonAlphanumeric = false;

    // Lockout is the second line behind the rate limiter: after five wrong passwords the account stops accepting
    // any for fifteen minutes. Without these the columns existed but nothing set them, so a guess could run forever.
    // The limiter is what stops a fast online guess; lockout is what stops a slow one against one account.
    // ADR-0047.
    options.Lockout.AllowedForNewUsers = true;
    options.Lockout.MaxFailedAccessAttempts = 5;
    options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
});

// A fixed-window limiter per client address on the sign-in endpoint. It is the primary defense against online
// guessing, because lockout alone lets a caller deny service to a known username by failing on purpose. Partitioned
// by address so one attacker cannot exhaust another caller's budget. The queue is zero: a refused request is 429 now,
// not queued behind a window that may never free. ADR-0047.
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy(LoginRateLimiter.PolicyName, context =>
        RateLimitPartition.GetFixedWindowLimiter(
            context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 10,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
            }));
});

builder.Services.AddSingleton(TimeProvider.System);

// Minting a GitHub App installation token is a library call, not a spawned CLI (ADR-0039). Enabled means
// every coordinate is required and is validated at startup, so a host that cannot mint refuses to start
// rather than answering every claim with a 503; disabled means a claim simply carries no installation token.
// The client is chosen once from configuration, which cannot change after startup, so a scoped factory is
// enough — and the disabled branch is a singleton that never touches the database context.
builder.Services.AddGitHubIntegration(builder.Configuration);
builder.Services.AddScoped<GitHubCredentialService>();
builder.Services.AddScoped<IGitHubCredentialClient>(sp =>
    sp.GetRequiredService<GitHubCredentialService>().Enabled
        ? new GitHubCredentialClient(sp.GetRequiredService<GitHubCredentialService>())
        : DisabledGitHubCredentialClient.Instance);

// Bind and validate at startup rather than reading configuration at the top level: a Control Plane
// configured to mint must refuse to start when its Gateway coordinates are absent or unusable, instead
// of starting and answering every claim with 503 because each mint is unauthorized. ValidateOnStart
// fails host construction, before the first request. SPEC §19.
builder.Services
    .AddOptions<GatewayOptions>()
    .Bind(builder.Configuration.GetSection(GatewayOptions.SectionName))
    .Validate(
        options => !options.Enabled
            || (!string.IsNullOrWhiteSpace(options.OperatorToken)
                && Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out _)),
        "LlmGateway:Enabled=true requires LlmGateway:OperatorToken and an absolute LlmGateway:BaseUrl.")
    .ValidateOnStart();
builder.Services.AddSingleton(sp => sp.GetRequiredService<IOptions<GatewayOptions>>().Value);
builder.Services.AddSingleton(sp =>
{
    var options = sp.GetRequiredService<GatewayOptions>();
    var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
    // With minting disabled the concrete client is never used, so BaseAddress stays unset; when it is
    // enabled, startup validation has already proved the URL absolute.
    if (options.Enabled)
    {
        client.BaseAddress = new Uri(options.BaseUrl!, UriKind.Absolute);
    }

    return client;
});
builder.Services.AddScoped<ILifecycleGatewayClient>(sp => sp.GetRequiredService<GatewayOptions>().Enabled
    ? new HttpLifecycleGatewayClient(sp.GetRequiredService<HttpClient>(), sp.GetRequiredService<GatewayOptions>())
    : new DisabledLifecycleGatewayClient());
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

// The event log would otherwise grow without bound. The sweep is policy-driven, bounded per pass, and
// safe with two instances because it locks candidate rows with SKIP LOCKED. SPEC §19, ADR-0042.
builder.Services
    .AddOptions<EventRetentionOptions>()
    .Bind(builder.Configuration.GetSection(EventRetentionOptions.SectionName))
    .Validate(
        options => options.Window > TimeSpan.Zero && options.Interval > TimeSpan.Zero && options.MaxEventsPerPass > 0,
        "ControlPlane:EventRetention needs a positive Window, Interval, and MaxEventsPerPass, or a sweep could delete nothing or never stop.")
    .Validate(
        options => options.ExemptEventTypes is { } exempt
            && exempt.All(type => !string.IsNullOrWhiteSpace(type)),
        "ControlPlane:EventRetention:ExemptEventTypes cannot be null or contain a blank event name.")
    .ValidateOnStart();
builder.Services.AddSingleton(sp => sp.GetRequiredService<IOptions<EventRetentionOptions>>().Value);
builder.Services.AddScoped<IEventRetentionStore, PostgresEventRetentionStore>();
if (builder.Configuration.GetValue($"{EventRetentionOptions.SectionName}:Enabled", true))
{
    builder.Services.AddHostedService<EventRetentionService>();
}

// The deadline reconciler: enforces every run's absolute deadline, drives a stopped run to Finished,
// and records its cleanup. It is the background pass SPEC §3 ("every attempt has a bounded lifetime")
// needs, without which a run that reaches Terminating sits there forever. SPEC §11.2, §16.5, ADR-0027.
builder.Services
    .AddOptions<ReconcilerOptions>()
    .Bind(builder.Configuration.GetSection(ReconcilerOptions.SectionName))
    .Validate(
        options => options.Interval > TimeSpan.Zero && options.MaxRunsPerPass > 0,
        "ControlPlane:Reconciler needs a positive Interval and MaxRunsPerPass, or the deadline would never be enforced.")
    .ValidateOnStart();
builder.Services.AddSingleton(sp => sp.GetRequiredService<IOptions<ReconcilerOptions>>().Value);
builder.Services.AddScoped<IRunReconcilerStore>(sp => new PostgresRunReconcilerStore(
    sp.GetRequiredService<ControlPlaneDbContext>(),
    sp.GetRequiredService<ILifecycleGatewayClient>(),
    sp.GetRequiredService<IGitHubCredentialClient>(),
    sp.GetRequiredService<ILogger<PostgresRunReconcilerStore>>()));
if (builder.Configuration.GetValue($"{ReconcilerOptions.SectionName}:Enabled", true))
{
    builder.Services.AddHostedService<RunReconcilerService>();
}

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

// The `users` verb runs before the host starts: it is a developer command over the credential file the host reads,
// not an endpoint. It needs the built container (for the project store) and the host's own configuration, so it is
// dispatched here rather than from a separate executable that would have to repeat both. ADR-0046.
if (args.Contains(UsersCommand.Verb, StringComparer.Ordinal))
{
    // `create`, `delete`, and `list` are file operations; only `provision` and a `create` without --project-id
    // need the database, and that command migrates on demand. Migrating here would make a credential command
    // require a running PostgreSQL for work it does not do.
    var verbAt = Array.IndexOf(args, UsersCommand.Verb);
    return await UsersCommand.RunAsync(args[verbAt..], app.Services);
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
