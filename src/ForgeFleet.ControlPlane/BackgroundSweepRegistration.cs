using ForgeFleet.ControlPlane.Events;
using ForgeFleet.ControlPlane.GitHub;
using ForgeFleet.ControlPlane.Persistence;
using ForgeFleet.ControlPlane.Reconciliation;
using Microsoft.Extensions.Options;

namespace ForgeFleet.ControlPlane;

/// <summary>
/// The Control Plane's two background passes: the event-retention sweep and the run deadline reconciler. They are one
/// extension because an operator enables, disables, and tunes them together in one configuration section each, and
/// because the options validation belongs with the service it guards. SPEC §19, ADR-0027, ADR-0042.
/// </summary>
internal static class BackgroundSweepRegistration
{
    public static WebApplicationBuilder AddBackgroundSweeps(this WebApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        // The event log would otherwise grow without bound. The sweep is policy-driven, bounded per pass, and
        // safe with two instances because it locks candidate rows with SKIP LOCKED. SPEC §19, ADR-0042.
        builder.Services
            .AddOptions<EventRetentionOptions>()
            .Bind(builder.Configuration.GetSection(EventRetentionOptions.SectionName))
            .Validate(
                static options => options.Window > TimeSpan.Zero && options.Interval > TimeSpan.Zero && options.MaxEventsPerPass > 0,
                "ControlPlane:EventRetention needs a positive Window, Interval, and MaxEventsPerPass, or a sweep could delete nothing or never stop.")
            .Validate(
                static options => options.ExemptEventTypes is { } exempt
                    && exempt.All(static type => !string.IsNullOrWhiteSpace(type)),
                "ControlPlane:EventRetention:ExemptEventTypes cannot be null or contain a blank event name.")
            .ValidateOnStart();
        builder.Services.AddSingleton(static sp => sp.GetRequiredService<IOptions<EventRetentionOptions>>().Value);
        builder.Services.AddScoped<IEventRetentionStore, PostgresEventRetentionStore>();
        if (builder.Configuration.GetValue($"{EventRetentionOptions.SectionName}:Enabled", true))
        {
            builder.Services.AddHostedService<EventRetentionService>();
        }

        // The deadline reconciler: enforces every run's absolute deadline, drives a stopped run to Finished,
        // and records its cleanup. It is the background pass SPEC §3 ("every attempt has a bounded lifetime")
        // needs, without which a run that reaches Terminating sits there forever. SPEC §11.2, §16.5, ADR-0027.
        builder.Services
            .AddOptions<ReconcilerOptions>()
            .Bind(builder.Configuration.GetSection(ReconcilerOptions.SectionName))
            .Validate(
                static options => options.Interval > TimeSpan.Zero && options.MaxRunsPerPass > 0,
                "ControlPlane:Reconciler needs a positive Interval and MaxRunsPerPass, or the deadline would never be enforced.")
            .ValidateOnStart();
        builder.Services.AddSingleton(static sp => sp.GetRequiredService<IOptions<ReconcilerOptions>>().Value);
        builder.Services.AddScoped<IRunReconcilerStore>(static sp => new PostgresRunReconcilerStore(
            sp.GetRequiredService<ControlPlaneDbContext>(),
            sp.GetRequiredService<ILifecycleGatewayClient>(),
            sp.GetRequiredService<IGitHubCredentialClient>(),
            sp.GetRequiredService<ILogger<PostgresRunReconcilerStore>>()));
        if (builder.Configuration.GetValue($"{ReconcilerOptions.SectionName}:Enabled", true))
        {
            builder.Services.AddHostedService<RunReconcilerService>();
        }

        return builder;
    }
}
