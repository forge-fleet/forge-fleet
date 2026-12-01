using ForgeFleet.ControlPlane.Persistence;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// Boots the real Control Plane pipeline against a real PostgreSQL database. The JSON options,
/// the in-memory-free store, and the Contracts applier are the production wiring; only the
/// authentication scheme and the connection string are substituted.
/// </summary>
public sealed class ControlPlaneFactory(string connectionString) : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        // The fixture created the schema already; migrating again per host is wasted work.
        builder.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:ControlPlane"] = connectionString,
                ["ControlPlane:MigrateOnStartup"] = "false",
            }));

        builder.ConfigureServices(services =>
        {
            services
                .AddAuthentication(TestAuthHandler.SchemeName)
                .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(
                    TestAuthHandler.SchemeName,
                    configureOptions: null);
        });
    }

    /// <summary>Seeds a run directly through the database, the way a create-run API eventually will.</summary>
    public void SeedRun(string runId, Contracts.Lifecycle.AgentRunState target = Contracts.Lifecycle.AgentRunState.Running)
    {
        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();

        var now = DateTimeOffset.UtcNow;
        var run = new Contracts.Lifecycle.AgentRun
        {
            RunId = runId,
            TaskId = "task-1",
            AgentId = "developer",
            AttemptId = "attempt-1",
            LeaseEpoch = 1,
            Deadline = now.AddHours(1),
            CreatedAt = now,
        };

        Contracts.Lifecycle.AgentRunState[] path = target == Contracts.Lifecycle.AgentRunState.Finalizing
            ? [Contracts.Lifecycle.AgentRunState.Starting, Contracts.Lifecycle.AgentRunState.Running, Contracts.Lifecycle.AgentRunState.Finalizing]
            : [Contracts.Lifecycle.AgentRunState.Starting, Contracts.Lifecycle.AgentRunState.Running];

        foreach (var step in path)
        {
            run.TryTransition(step, now);
        }

        db.AgentRuns.Add(AgentRunRecord.FromDomain(run));
        db.SaveChanges();
    }
}
