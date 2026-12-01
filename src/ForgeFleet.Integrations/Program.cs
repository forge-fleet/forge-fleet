using ForgeFleet.Integrations;
using ForgeFleet.Shared;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

// The Integrations process holds credentials the agent must never see (SPEC §22). For M0 it
// exposes one operation: mint a GitHub App installation token for a named set of repositories with
// least-privilege permissions. It does not run inside an agent Pod and reads no agent input beyond
// the repository names and the requested permission set (SPEC §18.1).
//
// This file is wiring only. The command itself is IssueTokenCommand, resolved as a service, so its
// parsing and reporting are testable without a process.
var builder = Host.CreateApplicationBuilder(args);
builder.Configuration.AddLocalSettingsFile();

builder.Services
    .AddOptions<GitHubAppOptions>()
    .Bind(builder.Configuration.GetSection(GitHubAppOptions.SectionName));

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(CommandOutput.Console);
builder.Services.AddSingleton(services =>
{
    // The guard knows the roots an agent can read: this checkout and any workspace root.
    // Anything under them is refused even if it is otherwise a valid 0600 PEM.
    var configuration = services.GetRequiredService<IConfiguration>();
    var forbidden = new List<string>
    {
        Directory.GetCurrentDirectory(),
        configuration["Integrations:WorkspaceRoot"] ?? string.Empty,
    };

    return new PrivateKeyGuard(forbidden);
});

builder.Services.AddHttpClient<IGitHubInstallationTokenClient, GitHubInstallationTokenClient>();
builder.Services.AddSingleton<GitHubAppTokenService>();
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
