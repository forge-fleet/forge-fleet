using OpenTelemetry.Exporter;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace ForgeFleet.ControlPlane.Observability;

/// <summary>
/// Registers the OpenTelemetry tracing pipeline. The spans on the existing endpoints are the ASP.NET Core
/// request spans, which already carry a trace id, and <see cref="ObservabilityActivity"/> decorates them
/// with the allowlisted correlation attributes. Export is OTLP/HTTP and only when an endpoint is configured,
/// so an unconfigured host starts without a collector. SPEC §16.11, §19.2.
/// </summary>
public static class ObservabilityRegistration
{
    /// <param name="options">
    /// The host's observability settings. <c>Program</c> validates the same bound value after the host is
    /// built and refuses to serve a malformed endpoint, so a value reaching here is empty or absolute.
    /// </param>
    public static IServiceCollection AddControlPlaneObservability(
        this IServiceCollection services,
        ObservabilityOptions options)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);

        services
            .AddOpenTelemetry()
            .WithTracing(builder =>
            {
                builder
                    .SetResourceBuilder(ResourceBuilder.CreateDefault().AddService("forgefleet-control-plane"))
                    // The request span is what already exists on every endpoint; enriching it rather than
                    // adding a second span keeps one trace per request. SPEC §19.2.
                    .AddAspNetCoreInstrumentation();

                if (!string.IsNullOrWhiteSpace(options.OtlpEndpoint))
                {
                    // A value that is neither empty (tracing off) nor an absolute URL is refused here, at
                    // startup, rather than leaving tracing silently off for a value the operator believes
                    // configured — the substitution SPEC §16.3 forbids. SPEC §16.11, §19.2.
                    if (!ObservabilityOptions.IsValid(options))
                    {
                        throw new InvalidOperationException(
                            $"{ObservabilityOptions.SectionName}:OtlpEndpoint must be an absolute URL "
                            + $"(for example http://collector:4318) or empty; '{options.OtlpEndpoint}' is neither. SPEC §19.2.");
                    }

                    var endpoint = new Uri(options.OtlpEndpoint, UriKind.Absolute);
                    builder.AddOtlpExporter(exporter =>
                    {
                        exporter.Endpoint = endpoint;
                        // The setting is documented as an OTLP/HTTP collector URL; the exporter's default is
                        // gRPC, so the protocol is selected explicitly rather than left to the default and
                        // silently disagreeing with the name. SPEC §19.2.
                        exporter.Protocol = OtlpExportProtocol.HttpProtobuf;
                    });
                }
            });

        return services;
    }
}
