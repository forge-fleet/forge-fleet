using System.Diagnostics;
using ForgeFleet.Contracts.Observability;

namespace ForgeFleet.ControlPlane.Observability;

/// <summary>
/// The scrape endpoint <c>GET /metrics</c> from SPEC §19.2. Every number is read from a durable table on each
/// scrape by <see cref="IMetricsStore"/>, so two instances against one database return the same body
/// (AGENTS.md rule 4). The body is Prometheus's text format, rendered by <see cref="PrometheusTextWriter"/>.
/// </summary>
/// <remarks>
/// Scraping is not an operator capability: Prometheus holds no operator token, and the values are
/// aggregates — counts of runs and deliveries, never a run's payload, task text, or a credential. The whole
/// allowlist a sample may carry is <see cref="ForgeFleet.Contracts.Observability.ObservabilityAttributes"/>,
/// which is what SPEC §16.11's "never store tokens, prompts, or full payloads" means for a metric. An
/// authenticated caller is not required for the same reason <c>/healthz</c> has none.
/// </remarks>
public static class MetricsEndpoints
{
    public static IEndpointRouteBuilder MapMetricsEndpoint(this IEndpointRouteBuilder endpoints)
    {
        // A literal top-level path beside /healthz, so it cannot shadow /v1/… and a scraper needs no token.
        endpoints.MapGet("/metrics", ReadAsync);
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
