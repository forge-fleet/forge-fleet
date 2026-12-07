namespace ForgeFleet.ControlPlane.Observability;

/// <summary>
/// One metric family: a name, its Prometheus type, its help text, and every series it currently has.
/// A family is rendered as the <c>HELP</c>/<c>TYPE</c> header plus one line per sample, which is what a
/// scraper parses. SPEC §19.2.
/// </summary>
/// <param name="Name">The metric name, from <see cref="MetricNames"/>.</param>
/// <param name="Type">Whether the value is a gauge or a counter.</param>
/// <param name="Help">The one-line description a scrape records alongside the series.</param>
/// <param name="Samples">Every series the durable tables currently produce.</param>
public sealed record MetricFamily(
    string Name,
    MetricType Type,
    string Help,
    IReadOnlyList<MetricSample> Samples);
