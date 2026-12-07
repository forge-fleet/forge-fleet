using System.Diagnostics;
using ForgeFleet.Contracts.Observability;
using ForgeFleet.ControlPlane.Authorization;

namespace ForgeFleet.ControlPlane.Observability;

/// <summary>
/// The scrape endpoint <c>GET /metrics</c> from SPEC §19.2. Every number is read from a durable table on each
/// scrape by <see cref="IMetricsStore"/>, so two instances against one database return the same body
/// (AGENTS.md rule 4). The body is Prometheus's text format, rendered by <see cref="PrometheusTextWriter"/>.
/// </summary>
/// <remarks>
/// The values are aggregates — counts of runs and deliveries, never a run's payload, task text, or a
/// credential, and the whole allowlist a sample may carry is
/// <see cref="ObservabilityAttributes"/> (SPEC §16.11). They are
/// nevertheless platform-wide, so the read is gated by the <c>metrics</c> capability the way ADR-0033 gates
/// the worker registry: SPEC §19.2 requires auth on every API, an unauthenticated scrape is <c>401</c>, and an
/// authenticated caller without the capability is <c>403</c>. Prometheus therefore scrapes with an operator
/// token, not anonymously.
/// </remarks>
public static class MetricsEndpoints
{
    public static IEndpointRouteBuilder MapMetricsEndpoint(this IEndpointRouteBuilder endpoints)
    {
        // A literal top-level path beside /healthz, so it cannot shadow /v1/…. The capability is endpoint
        // metadata, so the authorization pipeline refuses a caller without it before the handler runs
        // (ADR-0031, ADR-0033, ADR-0037).
        endpoints.MapGet("/metrics", ReadAsync).RequireAuthorization(ControlPlaneCapabilities.Metrics);
        return endpoints;
    }

    private static async Task<IResult> ReadAsync(IMetricsStore store, CancellationToken cancellationToken)
    {
        var families = await store.ReadAsync(cancellationToken);

        // The scrape is a span too, and its trace id is on it, so a slow /metrics is diagnosable in the
        // same trace view as any other request. SPEC §16.11.
        if (Activity.Current is { } activity)
        {
            activity.SetTag(ObservabilityAttributes.TraceId.Key, activity.TraceId.ToHexString());
        }

        return Results.Text(PrometheusTextWriter.Write(families), "text/plain; version=0.0.4; charset=utf-8");
    }
}
