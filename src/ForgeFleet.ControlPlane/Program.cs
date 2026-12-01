using ForgeFleet.Shared;

var builder = WebApplication.CreateBuilder(args);
builder.Configuration.AddLocalSettingsFile();

var app = builder.Build();

// Placeholder surface so the process is runnable while the API is designed in
// SPEC §12.3. Real endpoints land with the lifecycle foundation milestone.
app.MapGet("/healthz", () => Results.Ok(new { status = "ok" }));

app.MapGet("/v1/agent-runs/{runId}", (string runId) =>
    Results.Problem(
        title: "Not implemented",
        detail: $"The run control API (SPEC §12.3) is designed but not built yet. Requested run '{runId}'.",
        statusCode: StatusCodes.Status501NotImplemented));

await app.RunAsync();

internal static partial class Program;
