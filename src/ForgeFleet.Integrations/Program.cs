using ForgeFleet.Integrations;
using ForgeFleet.Shared;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

// The Integrations process holds credentials the agent must never see (SPEC §22). It exposes the same
// mint-and-revoke surface the Control Plane uses as a library, plus a one-shot `issue` command so an
// operator can reproduce a mint without a running host (SPEC §18.1).
//
// This file is wiring only. Both entry points resolve the same services through
// GitHubIntegrationServices, so the CLI and the Control Plane cannot drift into two implementations.
var builder = Host.CreateApplicationBuilder(args);
builder.Configuration.AddLocalSettingsFile();

builder.Services.AddGitHubIntegration(builder.Configuration);
builder.Services.AddSingleton(CommandOutput.Console);
builder.Services.AddSingleton<IssueTokenCommand>();

var host = builder.Build();

// A one-shot command keeps the M0 demonstration reproducible without a long-running service.
// `dotnet run --project src/ForgeFleet.Integrations -- issue --repo owner/name --permission contents:write`
if (args.Contains("issue", StringComparer.Ordinal))
{
    var command = host.Services.GetRequiredService<IssueTokenCommand>();
    return await command.RunAsync(args, CancellationToken.None);
}

var output = host.Services.GetRequiredService<CommandOutput>();
// Printing usage is not cancellable work: there is no token in scope, so opt out explicitly
// rather than leaving the analyzer to guess.
await output.Out.WriteLineAsync(
    "ForgeFleet.Integrations — GitHub App installation tokens (SPEC §18.1).".AsMemory(),
    CancellationToken.None);
await output.Out.WriteLineAsync(
    "  issue --repo <owner/name> [--repo <owner/name>] [--permission <name>:<level>]".AsMemory(),
    CancellationToken.None);
return 0;
