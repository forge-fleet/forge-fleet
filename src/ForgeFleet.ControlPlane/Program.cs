using System.Text.Json.Serialization;
using ForgeFleet.ControlPlane;
using ForgeFleet.ControlPlane.AgentRuns;
using ForgeFleet.ControlPlane.Deliveries;
using ForgeFleet.ControlPlane.Events;
using ForgeFleet.ControlPlane.Leases;
using ForgeFleet.ControlPlane.Persistence;
using ForgeFleet.ControlPlane.Workers;
using ForgeFleet.Shared;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);
builder.Configuration.AddLocalSettingsFile();

// The SPEC §12.3 examples use string enum values ("Steer", "Accepted"); without this converter
// System.Text.Json would only accept numbers, so the documented wire shape would fail.
builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));

// Development uses locally issued JWTs so command identity still comes from a signed token.
// Other environments stay fail-closed until a trusted production issuer is configured. SPEC §9.1.
if (builder.Environment.IsDevelopment())
{
    builder.Services
        .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
        .AddJwtBearer();
}
else
{
    builder.Services.AddAuthentication();
}

builder.Services.AddSingleton(TimeProvider.System);

// Bind and validate at startup rather than reading configuration at the top level: a Control Plane
// configured to mint must refuse to start when its Gateway coordinates are absent or unusable, instead
// of starting and answering every claim with 503 because each mint is unauthorised. ValidateOnStart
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
builder.Services.AddScoped<IAgentRunStore, PostgresAgentRunStore>();

// A lease is what makes Pending -> Starting reachable: the Worker claims one, renews it while it
// holds the run, and gives it up on shutdown. SPEC §11.3, ADR-0021.
builder.Services
    .AddOptions<LeaseOptions>()
    .Bind(builder.Configuration.GetSection(LeaseOptions.SectionName))
    .Validate(
        options => options.LeaseDuration > TimeSpan.Zero,
        "ControlPlane:Lease:LeaseDuration must be positive, or every granted lease would be born lapsed.");
builder.Services.AddScoped<ILeaseStore, PostgresLeaseStore>();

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

var app = builder.Build();

app.UseAuthentication();

app.MapGet("/healthz", () => Results.Ok(new { status = "ok" }));

app.MapAgentRunEndpoints();
app.MapAgentRunCommandEndpoints();
app.MapWorkerEndpoints();
app.MapLeaseEndpoints();
app.MapCommandDeliveryEndpoints();
app.MapAgentRunEventEndpoints();

app.InitializeDatabase();

await app.RunAsync();

public partial class Program
{
    /// <summary>Explicit ctor so the type is a class rather than a utility bag (S1118).</summary>
    protected Program()
    {
    }
}
