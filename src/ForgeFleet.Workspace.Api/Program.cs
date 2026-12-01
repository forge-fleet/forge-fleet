using ForgeFleet.Shared;

var builder = WebApplication.CreateBuilder(args);
builder.Configuration.AddLocalSettingsFile();

var app = builder.Build();

app.MapGet("/healthz", () => Results.Ok(new { status = "ok" }));

// Workspace API v1 (SPEC §12.2) accepts no arbitrary PodSpec and derives ownership
// from the attempt-scoped token. Endpoints arrive with the workspace milestone.
app.MapFallback(() => Results.Problem(
    title: "Not implemented",
    detail: "Workspace API v1 (SPEC §12.2) is designed but not implemented yet.",
    statusCode: StatusCodes.Status501NotImplemented));

await app.RunAsync();

internal static partial class Program;
