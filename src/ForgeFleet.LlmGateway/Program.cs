using ForgeFleet.Shared;

var builder = WebApplication.CreateBuilder(args);
builder.Configuration.AddLocalSettingsFile();

builder.Services.AddProblemDetails();

// The provider key is read once at startup and never logged, echoed, or handed to an
// agent. Agents will receive an opaque attempt-scoped token instead (SPEC LLM-01).
var providerBaseUrl = builder.Configuration["LlmGateway:Provider:BaseUrl"];
var providerKeyConfigured = !string.IsNullOrWhiteSpace(builder.Configuration["LlmGateway:Provider:ApiKey"]);

builder.Services.AddHttpClient("provider");

var app = builder.Build();

// Reports configuration presence, never the value.
app.MapGet("/healthz", () => Results.Ok(new
{
    status = "ok",
    provider = new
    {
        baseUrl = providerBaseUrl,
        keyConfigured = providerKeyConfigured,
    },
}));

// The vetted wire surface (SPEC §15) is added by the M0 BYOK spike. The Gateway is a
// metering and policy layer: it never holds the upstream key anywhere the agent can
// read it, and it never hosts a model itself.
app.MapFallback(() => Results.Problem(
    title: "Not implemented",
    detail: "The LLM Gateway wire API (SPEC §15) is designed but not implemented yet.",
    statusCode: StatusCodes.Status501NotImplemented));

await app.RunAsync();

internal static partial class Program;
