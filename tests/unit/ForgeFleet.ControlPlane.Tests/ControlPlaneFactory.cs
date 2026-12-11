using System.Globalization;
using ForgeFleet.ControlPlane.Audit;
using ForgeFleet.ControlPlane.GitHub;
using ForgeFleet.ControlPlane.Persistence;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// Boots the real Control Plane pipeline against a real PostgreSQL database. The JSON options,
/// the in-memory-free store, and the Contracts applier are the production wiring. A test substitutes
/// the connection string and, unless it asks for the real JWT bearer handler, the authentication scheme.
/// </summary>
public sealed class ControlPlaneFactory(
    string connectionString,
    bool authenticated = true,
    string subject = TestAuthHandler.Subject,
    IReadOnlyDictionary<string, string?>? extraSettings = null,
    ProjectScopingOptions? scoping = null,
    IReadOnlyList<string>? capabilities = null,
    Authorization.ICommandCapabilityPolicy? commandPolicy = null,
    string environment = "Development",
    IGitHubCredentialClient? gitHubCredentials = null,
    IList<string>? logs = null,
    string? webRoot = null,
    bool useRealJwtBearer = false,
    IAuthorizationAudit? authorizationAudit = null,
    ILifecycleGatewayClient? lifecycleGateway = null)
    : WebApplicationFactory<Program>
{
    private long _seededProjectId;

    /// <summary>
    /// The identity of the project every seed uses. When seeding is enabled the host creates it; when a
    /// test creates its own project and points the token at it, this is the project the token names, so
    /// <see cref="SeedTask"/> still writes into the right tenant. SPEC §10, ADR-0030.
    /// </summary>
    public long ProjectId => _seededProjectId;

    /// <summary>
    /// The project the token names, or <see langword="null"/> when the token carries no claim. Set once
    /// the seeded project's identity is known, because the claim is a string and the id is a number.
    /// </summary>
    private string? Project { get; set; } = (scoping ?? ProjectScopingOptions.Default).Project?.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// The clock the host resolves. Only the replay-expiry test moves it; every other test reads it
    /// as it stands. Created here rather than in the host so the test owns the same instance the
    /// endpoint sees.
    /// </summary>
    public MutableTimeProvider Clock { get; } = new(DateTimeOffset.UtcNow);

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        // Production boots the real "no authentication scheme" wiring of ADR-0003, which is the only way to
        // reach a challenge that has no scheme to delegate to. Every other test stays in Development.
        builder.UseEnvironment(environment);

        // A console-serving test needs an index.html the static-file middleware can find. The production image
        // copies Vite's dist there; the repository does not commit that build output.
        if (webRoot is not null)
        {
            builder.UseWebRoot(webRoot);
        }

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
                // Retention would delete a test's old event history the moment the host starts. Tests that
                // exercise it drive the store or the service pass directly. ADR-0042.
                ["ControlPlane:EventRetention:Enabled"] = "false",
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

            if (logs is not null)
            {
                // Captures every formatted log line the host writes, so a test can assert a credential never
                // reached one. The provider is additive, so the real logging stays in place. ADR-0039.
                services.AddSingleton<ILoggerProvider>(new CapturingLoggerProvider(line => logs.Add(line)));
            }

            if (lifecycleGateway is not null)
            {
                // A host whose Gateway surface is a substitute: a claim's mint and a finish report's revoke
                // both go to it, so a test can assert the credential lifecycle without a network. ADR-0026.
                services.RemoveAll<ILifecycleGatewayClient>();
                services.AddSingleton(lifecycleGateway);
            }

            if (gitHubCredentials is not null)
            {
                // A host whose GitHub surface is a substitute: the claim's mint, the release's revoke, and the
                // reconciler's retry all go to it, so a test asserts what the Control Plane asked for without
                // a network. ADR-0039.
                services.RemoveAll<IGitHubCredentialClient>();
                services.AddSingleton(gitHubCredentials);
            }

            if (authorizationAudit is not null)
            {
                // A refusal is written to PostgreSQL in production. A test that proves the refusal without a
                // database supplies a recorder, so the real bearer and authorization pipeline still runs.
                services.RemoveAll<IAuthorizationAudit>();
                services.AddScoped(_ => authorizationAudit);
            }

            if (commandPolicy is not null)
            {
                // A substitute policy lets a test prove an unmapped command type is refused rather than
                // relying on the contract having a type with no mapping today. SPEC §9.1, ADR-0031.
                services.RemoveAll<Authorization.ICommandCapabilityPolicy>();
                services.AddSingleton(commandPolicy);
            }

            // No scheme is registered outside Development (ADR-0003), so a test booting that environment must
            // not add one: the absence is the condition the 401-vs-500 behaviour depends on. This is
            // Program's own predicate, so the factory and the host cannot disagree about which environments
            // have a scheme.
            if (!string.Equals(environment, Environments.Development, StringComparison.OrdinalIgnoreCase))
            {
                services.RemoveAll<IAuthenticationSchemeProvider>();
                services.RemoveAll<IAuthenticationService>();
                services.AddAuthentication();
            }
            else if (!useRealJwtBearer)
            {
                var authentication = services.AddAuthentication(
                    authenticated ? TestAuthHandler.SchemeName : AnonymousAuthHandler.SchemeName);

                if (authenticated)
                {
                    // The subject is carried per factory, so a test can authenticate as an id of a chosen
                    // length without a static that a parallel test class would share.
                    authentication.AddScheme<TestAuthOptions, TestAuthHandler>(
                        TestAuthHandler.SchemeName,
                        options =>
                        {
                            options.Subject = subject;
                            // The capability claims the authorization policies read. Default is every
                            // capability, so a test opts into a refusal rather than out of one. ADR-0031.
                            options.Capabilities = capabilities ?? Authorization.ControlPlaneCapabilities.All;
                            // The primary project is the one this factory proves ownership of; any extra
                            // claims model an ambiguous token, so a test can exercise that refusal.
                            var extra = (scoping ?? ProjectScopingOptions.Default).ExtraClaims;
                            options.Projects = Project is null ? extra : [Project, .. extra];
                        });
                }
                else
                {
                    authentication.AddScheme<AuthenticationSchemeOptions, AnonymousAuthHandler>(
                        AnonymousAuthHandler.SchemeName,
                        configureOptions: null);
                }
            }
        });
    }

    /// <summary>
    /// Seeds the project the token names, owned by <paramref name="subject"/> unless <paramref name="projectOwner"/>
    /// says otherwise, once the host is built. A subject longer than the owner column models an invalid
    /// token, so it is skipped: seeding would fail the insert and mask the behaviour under test.
    /// </summary>
    protected override IHost CreateHost(IHostBuilder builder)
    {
        var host = base.CreateHost(builder);

        var options = scoping ?? ProjectScopingOptions.Default;
        if (options.Seed && subject.Length <= ControlPlaneDbContext.MaxIdentifierLength)
        {
            using var scope = host.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            var owner = options.Owner ?? subject;
            var existing = db.Projects.FirstOrDefault(p => p.OwnerActorId == owner);
            if (existing is null)
            {
                existing = new ProjectRecord
                {
                    OwnerActorId = owner,
                    DisplayName = "Test project",
                    CreatedAt = DateTimeOffset.UtcNow,
                };
                db.Projects.Add(existing);
                db.SaveChanges();
            }

            _seededProjectId = existing.ProjectId;
            Project ??= _seededProjectId.ToString(CultureInfo.InvariantCulture);
        }

        // A test that creates its own project disables seeding but still needs a task in that project.
        // The token's claim is already the numeric id in that case, so it is the seed target.
        if (_seededProjectId == 0
            && long.TryParse(Project, NumberStyles.None, CultureInfo.InvariantCulture, out var claimedProject))
        {
            _seededProjectId = claimedProject;
        }

        return host;
    }

    /// <summary>
    /// Seeds a task and its first revision and returns the minted task id. A run row now references the
    /// revision it executes, so a test that seeds a run directly needs a real task. SPEC §11.1.
    /// </summary>
    public long SeedTask()
    {
        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        return TestTasks.SeedAsync(db, ProjectId).GetAwaiter().GetResult();
    }

    /// <summary>
    /// Seeds a run directly through the database, bypassing the create endpoint. Only the command
    /// tests use this; the create tests go through HTTP so the insert path is covered. The attempt id
    /// derives from the run id because a run is now unique per attempt.
    /// </summary>
    public void SeedRun(long runId, Contracts.Lifecycle.AgentRunState target = Contracts.Lifecycle.AgentRunState.Running)
    {
        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();

        var now = DateTimeOffset.UtcNow;
        // Each seeded run gets its own task so a test can seed more than one: a revision is executed at
        // most once, and these runs are fixtures rather than revisions of one another. SPEC §11.1.
        var taskId = TestTasks.SeedAsync(db, ProjectId).GetAwaiter().GetResult();
        var run = new Contracts.Lifecycle.AgentRun
        {
            RunId = runId,
            ProjectId = this.ProjectId,
            TaskId = taskId,
            RequirementsRevision = 1,
            RepositoryUrl = "https://github.com/acme/repo.git",
            Branch = "main",
            Instruction = "do the work",
            AgentId = "developer",
            AttemptId = $"attempt-{runId.ToString(CultureInfo.InvariantCulture)}",
            Deadline = now.AddHours(1),
            CreatedAt = now,
        };
        run.AdvanceLeaseEpoch();

        Contracts.Lifecycle.AgentRunState[] path = target switch
        {
            Contracts.Lifecycle.AgentRunState.Pending => [],
            Contracts.Lifecycle.AgentRunState.Starting => [Contracts.Lifecycle.AgentRunState.Starting],
            Contracts.Lifecycle.AgentRunState.Running =>
                [Contracts.Lifecycle.AgentRunState.Starting, Contracts.Lifecycle.AgentRunState.Running],
            Contracts.Lifecycle.AgentRunState.Pausing =>
                [Contracts.Lifecycle.AgentRunState.Starting, Contracts.Lifecycle.AgentRunState.Running, Contracts.Lifecycle.AgentRunState.Pausing],
            Contracts.Lifecycle.AgentRunState.Paused =>
                [Contracts.Lifecycle.AgentRunState.Starting, Contracts.Lifecycle.AgentRunState.Running, Contracts.Lifecycle.AgentRunState.Pausing, Contracts.Lifecycle.AgentRunState.Paused],
            Contracts.Lifecycle.AgentRunState.Finalizing =>
                [Contracts.Lifecycle.AgentRunState.Starting, Contracts.Lifecycle.AgentRunState.Running, Contracts.Lifecycle.AgentRunState.Finalizing],
            Contracts.Lifecycle.AgentRunState.Terminating =>
                [Contracts.Lifecycle.AgentRunState.Starting, Contracts.Lifecycle.AgentRunState.Running, Contracts.Lifecycle.AgentRunState.Terminating],
            Contracts.Lifecycle.AgentRunState.Checkpointing =>
                [Contracts.Lifecycle.AgentRunState.Starting, Contracts.Lifecycle.AgentRunState.Running, Contracts.Lifecycle.AgentRunState.Terminating, Contracts.Lifecycle.AgentRunState.Checkpointing],
            Contracts.Lifecycle.AgentRunState.Finished =>
                [Contracts.Lifecycle.AgentRunState.Starting, Contracts.Lifecycle.AgentRunState.Running, Contracts.Lifecycle.AgentRunState.Terminating, Contracts.Lifecycle.AgentRunState.Finished],
            _ => throw new ArgumentOutOfRangeException(nameof(target), target, "Unhandled seed state."),
        };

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
    public void SeedEvents(long runId, int count)
    {
        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();

        var start = db.AgentEvents.Where(e => e.RunId == runId).Select(e => (long?)e.Sequence).Max() ?? 0;
        var now = DateTimeOffset.UtcNow;

        for (var i = 1; i <= count; i++)
        {
            db.AgentEvents.Add(new AgentEventRecord
            {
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
