using ForgeFleet.ControlPlane.Observability;
using ForgeFleet.ControlPlane.Persistence;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace ForgeFleet.ControlPlane.Observability;

/// <summary>
/// Registers the OpenTelemetry tracing pipeline. The spans on the existing endpoints are the ASP.NET Core
/// request spans, which already carry a trace id, and <see cref="ObservabilityActivity"/> decorates them
/// with the allowlisted correlation attributes. Export is OTLP/HTTP and only when an endpoint is
/// configured, so an unconfigured host starts without a collector. SPEC §16.11, §19.2.
/// </summary>
public static class ObservabilityRegistration
{
    public static IServiceCollection AddControlPlaneObservability(
        this IServiceCollection services,
        ObservabilityOptions options)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);

        var tracing = services
            .AddOpenTelemetry()
            .WithTracing(builder =>
            {
                builder
                    .SetResourceBuilder(ResourceBuilder.CreateDefault().AddService("forgefleet-control-plane"))
                    // The request span is what already exists on every endpoint; enriching it rather than
                    // adding a second span keeps one trace per request. SPEC §19.2.
                    .AddAspNetCoreInstrumentation();

                if (!string.IsNullOrWhiteSpace(options.OtlpEndpoint)
                    && Uri.TryCreate(options.OtlpEndpoint, UriKind.Absolute, out var endpoint))
                {
                    builder.AddOtlpExporter(exporter =>
                    {
                        exporter.Endpoint = endpoint;
                        // The setting is documented as an OTLP/HTTP collector URL; the exporter's default is
                        // gRPC, so the protocol is selected explicitly rather than left to the default and
                        // silently disagreeing with the name. SPEC §19.2.
                        exporter.Protocol = OpenTelemetry.Exporter.OtlpExportProtocol.HttpProtobuf;
                    });
                }
            });

        _ = tracing;
        return services;
    }
}
