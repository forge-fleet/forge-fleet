using System.Text.Json.Serialization;
using ForgeFleet.ControlPlane.AgentRuns;
using ForgeFleet.ControlPlane.Persistence;
using ForgeFleet.Shared;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;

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
builder.Services.AddDbContext<ControlPlaneDbContext>(options =>
    options
        .UseNpgsql(
            builder.Configuration.GetConnectionString("ControlPlane"),
            // One database holds a schema per service, and each schema owns its own migration
            // history. Without this, EF keeps the history in public and two contexts share it.
            npgsql => npgsql.MigrationsHistoryTable("__EFMigrationsHistory", ControlPlaneDbContext.Schema)));
builder.Services.AddScoped<IAgentRunStore, PostgresAgentRunStore>();

var app = builder.Build();

app.UseAuthentication();

app.MapGet("/healthz", () => Results.Ok(new { status = "ok" }));

app.MapAgentRunCommandEndpoints();

app.MapGet("/v1/agent-runs/{runId}", (string runId) =>
    Results.Problem(
        title: "Not implemented",
        detail: $"Run inspection (SPEC §12.3) is designed but not built yet. Requested run '{runId}'.",
        statusCode: StatusCodes.Status501NotImplemented));

app.InitializeDatabase();

await app.RunAsync();

public partial class Program
{
    /// <summary>Explicit ctor so the type is a class rather than a utility bag (S1118).</summary>
    protected Program()
    {
    }
}
