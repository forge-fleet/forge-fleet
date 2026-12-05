using ForgeFleet.ControlPlane.Persistence;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// Boots the real Control Plane pipeline against a real PostgreSQL database. The JSON options,
/// the in-memory-free store, and the Contracts applier are the production wiring; only the
/// authentication scheme and the connection string are substituted.
/// </summary>
public sealed class ControlPlaneFactory(
    string connectionString,
    bool authenticated = true,
    string subject = TestAuthHandler.Subject,
    IReadOnlyDictionary<string, string?>? extraSettings = null)
    : WebApplicationFactory<Program>
{
    /// <summary>
    /// The clock the host resolves. Only the replay-expiry test moves it; every other test reads it
    /// as it stands. Created here rather than in the host so the test owns the same instance the
    /// endpoint sees.
    /// </summary>
    public MutableTimeProvider Clock { get; } = new(DateTimeOffset.UtcNow);

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        // The fixture created the schema already; migrating again per host is wasted work.
        builder.ConfigureAppConfiguration((_, config) =>
        {
            var settings = new Dictionary<string, string?>
            {
                ["ConnectionStrings:ControlPlane"] = connectionString,
                ["ControlPlane:MigrateOnStartup"] = "false",
                // A test that pins a run's state must not have a background sweep move it. The reconciler's
                // own tests drive it directly (store tests) or boot a host with it enabled.
                ["ControlPlane:Reconciler:Enabled"] = "false",
            };

            if (extraSettings is not null)
            {
                foreach (var (key, value) in extraSettings)
                {
                    settings[key] = value;
                }
            }

            config.AddInMemoryCollection(settings);
        });

        builder.ConfigureServices(services =>
        {
            // Replace the host's TimeProvider.System singleton so a test can advance time.
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(Clock);

            var authentication = services.AddAuthentication(
                authenticated ? TestAuthHandler.SchemeName : AnonymousAuthHandler.SchemeName);

            if (authenticated)
            {
                // The subject is carried per factory, so a test can authenticate as an id of a chosen
                // length without a static that a parallel test class would share.
                authentication.AddScheme<TestAuthOptions, TestAuthHandler>(
                    TestAuthHandler.SchemeName,
                    options => options.Subject = subject);
            }
            else
            {
                authentication.AddScheme<AuthenticationSchemeOptions, AnonymousAuthHandler>(
                    AnonymousAuthHandler.SchemeName,
                    configureOptions: null);
            }
        });
    }

    /// <summary>
    /// Seeds a run directly through the database, bypassing the create endpoint. Only the command
    /// tests use this; the create tests go through HTTP so the insert path is covered. The attempt id
    /// derives from the run id because a run is now unique per attempt.
    /// </summary>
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
            AttemptId = $"attempt-{runId}",
            Deadline = now.AddHours(1),
            CreatedAt = now,
        };
        run.AdvanceLeaseEpoch();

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

    /// <summary>
    /// Seeds <paramref name="count"/> extra events after any the run already has, one per sequence, so a
    /// test can pin the endpoint's page-size bound without driving that many writes through the API.
    /// </summary>
    public void SeedEvents(string runId, int count)
    {
        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();

        var start = db.AgentEvents.Where(e => e.RunId == runId).Select(e => (long?)e.Sequence).Max() ?? 0;
        var now = DateTimeOffset.UtcNow;

        for (var i = 1; i <= count; i++)
        {
            db.AgentEvents.Add(new AgentEventRecord
            {
                EventId = $"evt-{Guid.NewGuid():n}",
                RunId = runId,
                Sequence = start + i,
                Type = Contracts.Events.AgentEventNames.CommandAccepted,
                Source = Contracts.Events.AgentEventSource.Observed,
                OccurredAt = now.AddTicks(i),
            });
        }

        db.SaveChanges();
    }
}
