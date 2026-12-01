using System.Text.Json;
using System.Text.Json.Serialization;
using ForgeFleet.LlmGateway;
using ForgeFleet.LlmGateway.Persistence;
using ForgeFleet.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);
builder.Configuration.AddLocalSettingsFile();

builder.Services.AddProblemDetails();

builder.Services
    .AddOptions<GatewayOptions>()
    .Bind(builder.Configuration.GetSection(GatewayOptions.SectionName));

builder.Services
    .AddOptions<ProviderOptions>()
    .Bind(builder.Configuration.GetSection(ProviderOptions.SectionName));

// A crash between claiming a concurrency slot and releasing it must not block the attempt forever,
// so a live slot is a lease that expires unless its owner renews it. SPEC §15.2, ADR-0012.
builder.Services
    .AddOptions<GrantLeaseOptions>()
    .Bind(builder.Configuration.GetSection(GrantLeaseOptions.SectionName));

// One named client carries the upstream credential. Refusing redirects keeps a provider from
// steering the Gateway to another host, and the fixed path in HttpProviderClient keeps
// arbitrary upstream URLs unreachable. SPEC LLM-05.
builder.Services.AddHttpClient<IProviderClient, HttpProviderClient>((services, http) =>
{
    var provider = services.GetRequiredService<IOptions<ProviderOptions>>().Value;
    http.Timeout = TimeSpan.FromSeconds(provider.TimeoutSeconds);
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
{
    AllowAutoRedirect = false,
});

builder.Services.AddSingleton(TimeProvider.System);
// The Gateway holds no request state: grants and their accounting live in PostgreSQL so any
// instance behind the load balancer can serve the next call. There is no in-process store and no
// switch to select one — a Gateway that kept the ledger locally would look healthy while each
// instance enforced a different budget. Tests use PostgreSQL too. SPEC §15.2.
var grantConnectionString = builder.Configuration.GetConnectionString("LlmGateway")
    ?? throw new InvalidOperationException(
        "ConnectionStrings:LlmGateway is required. Grant state must be shared between instances, not held in process.");

builder.Services.AddDbContextFactory<GrantDbContext>(options =>
    options.UseNpgsql(
        grantConnectionString,
        // One database holds a schema per service, and each schema owns its own migration
        // history. Without this, EF keeps the history in public and two contexts share it.
        npgsql => npgsql.MigrationsHistoryTable("__EFMigrationsHistory", GrantDbContext.Schema)));
builder.Services.AddSingleton<IGrantStore>(services =>
{
    var factory = services.GetRequiredService<IDbContextFactory<GrantDbContext>>();
    var lease = services.GetRequiredService<IOptions<GrantLeaseOptions>>().Value;

    // A lease shorter than the time a request can legitimately take would expire an honest request
    // and let a second one into a cap of one. Fail closed rather than run with a lease that can be
    // wrong. SPEC §15.2, ADR-0012.
    if (lease.LeaseDuration <= TimeSpan.Zero || lease.HeartbeatInterval <= TimeSpan.Zero)
    {
        throw new InvalidOperationException(
            "LlmGateway:Lease duration and heartbeat interval must be positive.");
    }

    if (lease.HeartbeatInterval >= lease.LeaseDuration)
    {
        throw new InvalidOperationException(
            "LlmGateway:Lease:HeartbeatInterval must be shorter than LlmGateway:Lease:LeaseDuration, or a live request could lose its slot between beats.");
    }

    // The reservation must outlive the lease it is held under, or a request still running when its
    // lease lapses would have its budget released before it can settle, which is the under-count in
    // issue #15. It must also outlive the longest call the Gateway will make, so that a request
    // which outlives its lease by the full provider timeout still finds its row to settle against.
    // Fail closed rather than run with a hold narrower than the window it protects.
    // SPEC §15.2, ADR-0017.
    if (lease.LapsedHoldDuration < lease.LeaseDuration)
    {
        throw new InvalidOperationException(
            "LlmGateway:Lease:LapsedHoldDuration must be at least LlmGateway:Lease:LeaseDuration, or a reservation could be released before its request can settle.");
    }

    var provider = services.GetRequiredService<IOptions<ProviderOptions>>().Value;
    if (lease.LapsedHoldDuration < TimeSpan.FromSeconds(provider.TimeoutSeconds))
    {
        throw new InvalidOperationException(
            "LlmGateway:Lease:LapsedHoldDuration must be at least LlmGateway:Provider:TimeoutSeconds, or a request that outlives its lease by the full provider timeout could have its reservation released before its usage is reported.");
    }

    return new PostgresGrantStore(factory, lease);
});
// Usage is metering evidence, queried on whichever instance answers. An in-process recorder would
// make that answer depend on the load balancer, so it is the same shared PostgreSQL store the
// grants use. SPEC LLM-05, AGENTS rule 4, ADR-0011.
builder.Services.AddSingleton<IUsageRecorder>(services =>
    new PostgresUsageRecorder(services.GetRequiredService<IDbContextFactory<GrantDbContext>>()));
builder.Services.AddSingleton<GrantService>();
builder.Services.AddSingleton<GatewayService>();

// Enum values are part of the operator and metering wire shape, so they are written as names
// rather than numbers — a numeric status is unreadable and silently changes meaning if an
// enum member is reordered.
builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
});

var app = builder.Build();

// Migration at startup keeps a fresh database usable without a manual step. It is switchable so an
// integration test can create its own schema instead.
if (app.Configuration.GetValue("LlmGateway:MigrateOnStartup", true))
{
    // The factory is registered unconditionally, so asking for it is what proves it. A null check
    // would describe a configuration this host does not have.
    var factory = app.Services.GetRequiredService<IDbContextFactory<GrantDbContext>>();
    await using var db = await factory.CreateDbContextAsync();
    await db.Database.MigrateAsync();
}

// Reports configuration presence, never the value. The key is probed here rather than read
// once at startup so the answer reflects the configuration the host is actually running with.
// SPEC LLM-01.
app.MapGet("/healthz", (IConfiguration configuration) => Results.Ok(new
{
    status = "ok",
    provider = new
    {
        baseUrl = configuration[$"{ProviderOptions.SectionName}:BaseUrl"],
        keyConfigured = !string.IsNullOrWhiteSpace(
            configuration[$"{ProviderOptions.SectionName}:ApiKey"]),
    },
}));

app.MapGatewayEndpoints();

app.MapFallback(() => Results.Problem(
    title: "Not implemented",
    detail: "Only the vetted BYOK wire surface (SPEC §15) is implemented: /v1/chat/completions and the operator grant endpoints.",
    statusCode: StatusCodes.Status501NotImplemented));

await app.RunAsync();

/// <summary>Entry point type. Public so the test host can boot the real pipeline, as the Control Plane does.</summary>
public partial class Program
{
    /// <summary>Explicit ctor so the type is a class rather than a utility bag (S1118).</summary>
    protected Program()
    {
    }
}
